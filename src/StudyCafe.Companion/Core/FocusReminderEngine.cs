using System.Windows.Threading;
using Microsoft.Win32;
using StudyCafe.Companion.Input;

namespace StudyCafe.Companion.Core;

/// <summary>
/// Tracks active user laptop usage when not in a Pomodoro focus session or scheduled break.
/// Triggers reminders after 5 minutes of active usage, repeating every 2 minutes thereafter.
/// Pauses accumulation when the user is idle (>60s without input) or the Windows session is locked.
/// Combines low-level input hooks with Win32 GetLastInputInfo fallback so silent hook eviction
/// or elevated windows never break activity detection.
/// </summary>
public sealed class FocusReminderEngine : IDisposable
{
    private const long HookSilenceThresholdMs = 15_000;
    private const long HookRecoveryCooldownMs = 60_000;

    private AppSettings _settings;
    private readonly DispatcherTimer? _timer;
    private readonly Func<long?>? _getSystemIdleMs;
    private readonly object _lock = new();

    private long _lastInputAtMs;
    private long _lastHookInputAtMs;
    private long _lastHookRecoveryAttemptMs;
    private int _activeSecondsSinceStageStart;
    private int _totalActiveUnfocusedSeconds;
    private bool _initialReminderSent;
    private bool _isSessionLocked;
    private string _currentPhase = "idle";
    private bool _isPaused;
    private bool _disposed;

    /// <summary>
    /// Event fired when a focus reminder threshold is met.
    /// The integer parameter is the total active unfocused minutes accumulated.
    /// </summary>
    public event Action<int>? ReminderTriggered;

    /// <summary>
    /// Raised when OS-level input (GetLastInputInfo) indicates active usage while low-level
    /// hooks have gone silent, or after sleep/unlock so hooks can be cleanly reinstalled.
    /// </summary>
    public event Action? HookRecoveryRequested;

    public int ActiveSecondsSinceStageStart
    {
        get { lock (_lock) return _activeSecondsSinceStageStart; }
    }

    public int TotalActiveUnfocusedSeconds
    {
        get { lock (_lock) return _totalActiveUnfocusedSeconds; }
    }

    public bool InitialReminderSent
    {
        get { lock (_lock) return _initialReminderSent; }
    }

    public bool IsSessionLocked
    {
        get { lock (_lock) return _isSessionLocked; }
    }

    public FocusReminderEngine(
        AppSettings? settings = null,
        bool startTimer = true,
        Func<long?>? getSystemIdleMs = null)
    {
        _settings = settings ?? AppSettings.Current;
        _getSystemIdleMs = getSystemIdleMs ?? (startTimer ? QuerySystemIdleMs : null);

        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        if (startTimer)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (_, _) => Tick();
            _timer.Start();
        }
    }

    private static long? QuerySystemIdleMs() =>
        GlobalInputHook.TryGetSystemIdleMilliseconds(out long idleMs) ? idleMs : null;

    /// <summary>
    /// Records that low-level mouse or keyboard activity was detected.
    /// </summary>
    public void RecordInput(long? customTimestampMs = null, bool fromLiveHook = false)
    {
        long now = customTimestampMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Interlocked.Exchange(ref _lastInputAtMs, now);
        if (fromLiveHook)
        {
            Interlocked.Exchange(ref _lastHookInputAtMs, now);
            lock (_lock)
            {
                if (_isSessionLocked)
                {
                    // Low-level hooks only fire on the unlocked interactive desktop, so live hook
                    // activity proves a missed SessionUnlock / PowerModes.Resume event.
                    _isSessionLocked = false;
                    App.Log("[FocusReminder] Live input received while session flagged locked; clearing stale lock state.");
                }
            }
        }
    }

    /// <summary>
    /// Updates the current timer engine phase and pause status.
    /// Resets the active usage accumulation if the user is in focus or on an active break.
    /// </summary>
    public void UpdateTimerState(string phase, bool isPaused)
    {
        lock (_lock)
        {
            _currentPhase = phase;
            _isPaused = isPaused;

            bool isFocusActive = (phase == "work" || phase == "work_overtime") && !isPaused;
            bool isBreakActive = phase == "break" && !isPaused;

            if (isFocusActive || isBreakActive)
            {
                _activeSecondsSinceStageStart = 0;
                _totalActiveUnfocusedSeconds = 0;
                _initialReminderSent = false;
            }
        }
    }

    /// <summary>
    /// Sets session lock state (can be called directly or via SystemEvents).
    /// </summary>
    public void SetSessionLocked(bool locked)
    {
        lock (_lock)
        {
            _isSessionLocked = locked;
            if (!locked)
            {
                RecordInput();
            }
        }
    }

    /// <summary>
    /// Updates settings dynamically when modified on disk.
    /// </summary>
    public void UpdateSettings(AppSettings settings)
    {
        lock (_lock)
        {
            _settings = settings;
        }
    }

    /// <summary>
    /// Evaluates active unfocused duration and triggers reminder events when thresholds are met.
    /// </summary>
    public void Tick(long? customNowMs = null)
    {
        int totalMinutesToNotify = 0;
        bool shouldNotify = false;
        bool shouldRecoverHooks = false;

        lock (_lock)
        {
            if (!_settings.FocusReminderEnabled)
            {
                return;
            }

            if (_isSessionLocked)
            {
                return;
            }

            bool isFocusActive = (_currentPhase == "work" || _currentPhase == "work_overtime") && !_isPaused;
            bool isBreakActive = _currentPhase == "break" && !_isPaused;

            if (isFocusActive || isBreakActive)
            {
                _activeSecondsSinceStageStart = 0;
                _totalActiveUnfocusedSeconds = 0;
                _initialReminderSent = false;
                return;
            }

            long now = customNowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            int idleThreshold = Math.Max(5, _settings.FocusReminderIdleThresholdSeconds);

            // Fallback to Win32 GetLastInputInfo so silent Windows hook eviction or UIPI
            // (elevated windows) never breaks active usage detection.
            long? sysIdleMs = _getSystemIdleMs?.Invoke();
            if (sysIdleMs.HasValue && sysIdleMs.Value >= 0 && sysIdleMs.Value <= idleThreshold * 1000L)
            {
                long sysLastInputMs = now - sysIdleMs.Value;
                long currentLastInput = Interlocked.Read(ref _lastInputAtMs);
                if (sysLastInputMs > currentLastInput)
                {
                    Interlocked.Exchange(ref _lastInputAtMs, sysLastInputMs);
                }

                long lastHookAt = Interlocked.Read(ref _lastHookInputAtMs);
                if (sysIdleMs.Value <= 3000 &&
                    (lastHookAt <= 0 || now - lastHookAt >= HookSilenceThresholdMs) &&
                    now - _lastHookRecoveryAttemptMs >= HookRecoveryCooldownMs)
                {
                    _lastHookRecoveryAttemptMs = now;
                    shouldRecoverHooks = true;
                }
            }

            // Do not accumulate until the user has performed at least one input action
            long lastInputAt = Interlocked.Read(ref _lastInputAtMs);
            if (lastInputAt <= 0)
            {
                return;
            }

            long idleSec = (now - lastInputAt) / 1000;
            if (idleSec > idleThreshold)
            {
                // User is idle / AFK: pause counter
                return;
            }

            // User is actively using the laptop outside of focus/break
            _activeSecondsSinceStageStart++;
            _totalActiveUnfocusedSeconds++;

            int initialThresholdSec = Math.Max(10, _settings.FocusReminderInitialMinutes * 60);
            int repeatThresholdSec = Math.Max(10, _settings.FocusReminderRepeatMinutes * 60);

            if (!_initialReminderSent)
            {
                if (_activeSecondsSinceStageStart >= initialThresholdSec)
                {
                    _initialReminderSent = true;
                    _activeSecondsSinceStageStart = 0;
                    totalMinutesToNotify = Math.Max(1, _totalActiveUnfocusedSeconds / 60);
                    shouldNotify = true;
                }
            }
            else
            {
                if (_activeSecondsSinceStageStart >= repeatThresholdSec)
                {
                    _activeSecondsSinceStageStart = 0;
                    totalMinutesToNotify = Math.Max(1, _totalActiveUnfocusedSeconds / 60);
                    shouldNotify = true;
                }
            }
        }

        if (shouldRecoverHooks)
        {
            try
            {
                App.Log("[FocusReminder] OS input active while low-level hooks silent; requesting hook recovery.");
                HookRecoveryRequested?.Invoke();
            }
            catch (Exception ex)
            {
                App.Log($"FocusReminderEngine: HookRecoveryRequested handler exception: {ex.Message}");
            }
        }

        if (shouldNotify)
        {
            try
            {
                App.Log($"[FocusReminder] Triggered after {totalMinutesToNotify}m of active unfocused usage.");
                ReminderTriggered?.Invoke(totalMinutesToNotify);
            }
            catch (Exception ex)
            {
                App.Log($"FocusReminderEngine: ReminderTriggered handler exception: {ex.Message}");
            }
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _activeSecondsSinceStageStart = 0;
            _totalActiveUnfocusedSeconds = 0;
            _initialReminderSent = false;
            Interlocked.Exchange(ref _lastInputAtMs, 0);
        }
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            App.Log("[FocusReminder] Session locked; pausing active usage counter.");
            SetSessionLocked(true);
        }
        else if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect)
        {
            App.Log($"[FocusReminder] Session unlocked ({e.Reason}); resuming counter and refreshing hooks.");
            SetSessionLocked(false);
            try { HookRecoveryRequested?.Invoke(); } catch { }
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            App.Log("[FocusReminder] System suspending; pausing active usage counter.");
            SetSessionLocked(true);
        }
        else if (e.Mode == PowerModes.Resume)
        {
            App.Log("[FocusReminder] System resumed; resuming counter and refreshing hooks.");
            SetSessionLocked(false);
            try { HookRecoveryRequested?.Invoke(); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _timer?.Stop();
    }
}

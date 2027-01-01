using System.Windows.Threading;
using Microsoft.Win32;
using StudyCafe.Companion.Input;

namespace StudyCafe.Companion.Core;

/// <summary>
/// Tracks active laptop usage outside of a Study Cafe focus session or scheduled break.
/// Uses expanding backoff (default 5m -> 12m -> 20m -> 30m), waits for natural task-switching
/// or input-lull breakpoints before nudging, and supports a self-timeboxed pre-commitment
/// countdown ("Finish up in 10m -> auto-open Study Cafe") to prevent annoyance and app quitting.
/// </summary>
public sealed class FocusReminderEngine : IDisposable
{
    private const long HookSilenceThresholdMs = 15_000;
    private const long HookRecoveryCooldownMs = 60_000;

    private AppSettings _settings;
    private readonly DispatcherTimer? _timer;
    private readonly Func<long?>? _getSystemIdleMs;
    private readonly Func<nint>? _getForegroundWindow;
    private readonly object _lock = new();

    private long _lastInputAtMs;
    private long _lastHookInputAtMs;
    private long _lastHookRecoveryAttemptMs;
    private int _activeSecondsSinceStageStart;
    private int _totalActiveUnfocusedSeconds;
    private int _remindersSentCount;
    private bool _awaitingBreakpoint;
    private int _breakpointWaitSeconds;
    private nint _breakpointStartWindow;
    private int _preCommitRemainingSeconds;
    private bool _isSessionLocked;
    private string _currentPhase = "idle";
    private bool _isPaused;
    private bool _disposed;

    /// <summary>
    /// Raised when a focus check-in threshold and natural breakpoint are reached.
    /// </summary>
    public event Action<FocusReminderTrigger>? ReminderTriggered;

    /// <summary>
    /// Raised whenever the self-timeboxed pre-commitment countdown starts, ticks, completes, or cancels.
    /// Null means no pre-commitment countdown is active; non-null is remaining seconds.
    /// </summary>
    public event Action<int?>? PreCommitmentChanged;

    /// <summary>
    /// Raised when the user's pre-commitment countdown reaches zero so Study Cafe opens automatically.
    /// </summary>
    public event Action? PreCommitmentCompleted;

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

    public int RemindersSentCount
    {
        get { lock (_lock) return _remindersSentCount; }
    }

    public bool InitialReminderSent
    {
        get { lock (_lock) return _remindersSentCount > 0; }
    }

    public bool IsAwaitingBreakpoint
    {
        get { lock (_lock) return _awaitingBreakpoint; }
    }

    public bool IsPreCommitActive
    {
        get { lock (_lock) return _preCommitRemainingSeconds > 0; }
    }

    public int PreCommitRemainingSeconds
    {
        get { lock (_lock) return _preCommitRemainingSeconds; }
    }

    public bool IsSessionLocked
    {
        get { lock (_lock) return _isSessionLocked; }
    }

    public FocusReminderEngine(
        AppSettings? settings = null,
        bool startTimer = true,
        Func<long?>? getSystemIdleMs = null,
        Func<nint>? getForegroundWindow = null)
    {
        _settings = settings ?? AppSettings.Current;
        _getSystemIdleMs = getSystemIdleMs ?? (startTimer ? QuerySystemIdleMs : null);
        _getForegroundWindow = getForegroundWindow ?? (startTimer ? GlobalInputHook.TryGetForegroundWindowHandle : null);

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
    /// Resets unfocused accumulation and cancels any pre-commitment if focus or break is active.
    /// </summary>
    public void UpdateTimerState(string phase, bool isPaused)
    {
        bool clearedPreCommit = false;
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
                _remindersSentCount = 0;
                _awaitingBreakpoint = false;
                _breakpointWaitSeconds = 0;
                _breakpointStartWindow = nint.Zero;

                if (_preCommitRemainingSeconds > 0)
                {
                    _preCommitRemainingSeconds = 0;
                    clearedPreCommit = true;
                }
            }
        }

        if (clearedPreCommit)
        {
            RaisePreCommitmentChanged(null);
        }
    }

    /// <summary>
    /// Starts a self-timeboxed wrap-up countdown ("Finish up in Xm -> auto-open Study Cafe").
    /// Silences reminders until the countdown finishes, then automatically opens Study Cafe.
    /// </summary>
    public void StartPreCommitment(int? minutes = null)
    {
        int remainingSec;
        lock (_lock)
        {
            int mins = minutes ?? _settings.FocusReminderPreCommitMinutes;
            remainingSec = Math.Max(10, mins * 60);
            _preCommitRemainingSeconds = remainingSec;
            _activeSecondsSinceStageStart = 0;
            _awaitingBreakpoint = false;
            _breakpointWaitSeconds = 0;
            _breakpointStartWindow = nint.Zero;
        }

        App.Log($"[FocusReminder] Pre-commitment started for {remainingSec}s.");
        RaisePreCommitmentChanged(remainingSec);
    }

    /// <summary>
    /// Cancels an active pre-commitment countdown and resumes normal tracking.
    /// </summary>
    public void CancelPreCommitment()
    {
        bool wasActive;
        lock (_lock)
        {
            wasActive = _preCommitRemainingSeconds > 0;
            _preCommitRemainingSeconds = 0;
            _activeSecondsSinceStageStart = 0;
            _awaitingBreakpoint = false;
            _breakpointWaitSeconds = 0;
            _breakpointStartWindow = nint.Zero;
        }

        if (wasActive)
        {
            App.Log("[FocusReminder] Pre-commitment cancelled.");
            RaisePreCommitmentChanged(null);
        }
    }

    /// <summary>
    /// Called when the user clicks "Start 5m Warm-up" (opens Study Cafe) so we give
    /// fresh breathing room to join/start without immediately re-triggering.
    /// </summary>
    public void AcknowledgeOpeningCafe()
    {
        bool wasPreCommit;
        lock (_lock)
        {
            wasPreCommit = _preCommitRemainingSeconds > 0;
            _preCommitRemainingSeconds = 0;
            _activeSecondsSinceStageStart = 0;
            _awaitingBreakpoint = false;
            _breakpointWaitSeconds = 0;
            _breakpointStartWindow = nint.Zero;
        }

        if (wasPreCommit)
        {
            RaisePreCommitmentChanged(null);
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
    /// Evaluates active unfocused duration, natural breakpoints, pre-commitment countdowns,
    /// and triggers reminder events when thresholds are met.
    /// </summary>
    public void Tick(long? customNowMs = null)
    {
        FocusReminderTrigger? triggerToFire = null;
        bool shouldRecoverHooks = false;
        bool preCommitTicked = false;
        int? preCommitStateToReport = null;
        bool preCommitCompleted = false;

        lock (_lock)
        {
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
                _remindersSentCount = 0;
                _awaitingBreakpoint = false;
                _breakpointWaitSeconds = 0;
                _breakpointStartWindow = nint.Zero;

                if (_preCommitRemainingSeconds > 0)
                {
                    _preCommitRemainingSeconds = 0;
                    preCommitTicked = true;
                    preCommitStateToReport = null;
                }
            }
            else if (_preCommitRemainingSeconds > 0)
            {
                // Pre-commitment countdown runs cleanly while the user wraps up their task
                _preCommitRemainingSeconds--;
                _totalActiveUnfocusedSeconds++;
                preCommitTicked = true;

                if (_preCommitRemainingSeconds <= 0)
                {
                    _preCommitRemainingSeconds = 0;
                    _activeSecondsSinceStageStart = 0;
                    _awaitingBreakpoint = false;
                    _breakpointWaitSeconds = 0;
                    _breakpointStartWindow = nint.Zero;
                    preCommitStateToReport = null;
                    preCommitCompleted = true;
                }
                else
                {
                    preCommitStateToReport = _preCommitRemainingSeconds;
                }
            }
            else if (_settings.FocusReminderEnabled)
            {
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
                if (lastInputAt > 0)
                {
                    long idleMs = Math.Max(0, now - lastInputAt);
                    long idleSec = idleMs / 1000;

                    if (idleSec <= idleThreshold)
                    {
                        // User is actively using the laptop outside of focus/break
                        _activeSecondsSinceStageStart++;
                        _totalActiveUnfocusedSeconds++;

                        int currentStageThresholdSec = GetCurrentStageThresholdSeconds();

                        if (_activeSecondsSinceStageStart >= currentStageThresholdSec)
                        {
                            nint currentWindow = _getForegroundWindow?.Invoke() ?? nint.Zero;
                            int pauseSec = Math.Min(
                                Math.Max(0, _settings.FocusReminderBreakpointPauseSeconds),
                                Math.Max(0, idleThreshold - 1));
                            int maxWaitSec = Math.Max(1, _settings.FocusReminderBreakpointMaxWaitSeconds);

                            if (!_awaitingBreakpoint)
                            {
                                _awaitingBreakpoint = true;
                                _breakpointWaitSeconds = 0;
                                _breakpointStartWindow = currentWindow;
                            }
                            else
                            {
                                _breakpointWaitSeconds++;
                            }

                            bool windowSwitched =
                                currentWindow != nint.Zero &&
                                _breakpointStartWindow != nint.Zero &&
                                currentWindow != _breakpointStartWindow;

                            bool inputPaused = pauseSec <= 0 || idleMs >= pauseSec * 1000L;
                            bool maxWaitReached = _breakpointWaitSeconds >= maxWaitSec;

                            if (windowSwitched || inputPaused || maxWaitReached)
                            {
                                _awaitingBreakpoint = false;
                                _breakpointWaitSeconds = 0;
                                _breakpointStartWindow = nint.Zero;
                                _activeSecondsSinceStageStart = 0;
                                _remindersSentCount++;
                                int totalMinutes = Math.Max(1, _totalActiveUnfocusedSeconds / 60);
                                triggerToFire = new FocusReminderTrigger(totalMinutes, _remindersSentCount);
                            }
                        }
                    }
                }
            }
        }

        if (preCommitTicked)
        {
            RaisePreCommitmentChanged(preCommitStateToReport);
        }

        if (preCommitCompleted)
        {
            try
            {
                App.Log("[FocusReminder] Pre-commitment countdown completed; opening Study Cafe.");
                PreCommitmentCompleted?.Invoke();
            }
            catch (Exception ex)
            {
                App.Log($"FocusReminderEngine: PreCommitmentCompleted handler exception: {ex.Message}");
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

        if (triggerToFire != null)
        {
            try
            {
                App.Log($"[FocusReminder] Triggered check-in #{triggerToFire.ReminderNumber} after {triggerToFire.TotalActiveUnfocusedMinutes}m of active unfocused usage.");
                ReminderTriggered?.Invoke(triggerToFire);
            }
            catch (Exception ex)
            {
                App.Log($"FocusReminderEngine: ReminderTriggered handler exception: {ex.Message}");
            }
        }
    }

    internal int GetCurrentStageThresholdSeconds()
    {
        if (_remindersSentCount <= 0)
        {
            return Math.Max(10, _settings.FocusReminderInitialMinutes * 60);
        }

        var backoff = _settings.FocusReminderBackoffMinutes;
        if (backoff is { Length: > 0 })
        {
            int idx = Math.Min(_remindersSentCount - 1, backoff.Length - 1);
            int mins = backoff[idx];
            if (mins > 0)
            {
                return Math.Max(10, mins * 60);
            }
        }

        return Math.Max(10, _settings.FocusReminderRepeatMinutes * 60);
    }

    public void Reset()
    {
        bool clearedPreCommit;
        lock (_lock)
        {
            clearedPreCommit = _preCommitRemainingSeconds > 0;
            _activeSecondsSinceStageStart = 0;
            _totalActiveUnfocusedSeconds = 0;
            _remindersSentCount = 0;
            _awaitingBreakpoint = false;
            _breakpointWaitSeconds = 0;
            _breakpointStartWindow = nint.Zero;
            _preCommitRemainingSeconds = 0;
            Interlocked.Exchange(ref _lastInputAtMs, 0);
        }

        if (clearedPreCommit)
        {
            RaisePreCommitmentChanged(null);
        }
    }

    private void RaisePreCommitmentChanged(int? remainingSeconds)
    {
        try
        {
            PreCommitmentChanged?.Invoke(remainingSeconds);
        }
        catch (Exception ex)
        {
            App.Log($"FocusReminderEngine: PreCommitmentChanged handler exception: {ex.Message}");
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

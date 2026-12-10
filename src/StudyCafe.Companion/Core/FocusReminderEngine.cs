using System.Windows.Threading;
using Microsoft.Win32;

namespace StudyCafe.Companion.Core;

/// <summary>
/// Tracks active user laptop usage when not in a Pomodoro focus session or scheduled break.
/// Triggers Windows toast reminders after 5 minutes of active usage, repeating every 2 minutes thereafter.
/// Pauses accumulation when the user is idle (>60s without input) or the Windows session is locked.
/// </summary>
public sealed class FocusReminderEngine : IDisposable
{
    private AppSettings _settings;
    private readonly DispatcherTimer? _timer;
    private readonly object _lock = new();

    private long _lastInputAtMs;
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

    public FocusReminderEngine(AppSettings? settings = null, bool startTimer = true)
    {
        _settings = settings ?? AppSettings.Current;

        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        if (startTimer)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (_, _) => Tick();
            _timer.Start();
        }
    }

    /// <summary>
    /// Records that low-level mouse or keyboard activity was detected.
    /// </summary>
    public void RecordInput(long? customTimestampMs = null)
    {
        long now = customTimestampMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Interlocked.Exchange(ref _lastInputAtMs, now);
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

            bool isFocusActive = phase == "work" && !isPaused;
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

            bool isFocusActive = _currentPhase == "work" && !_isPaused;
            bool isBreakActive = _currentPhase == "break" && !_isPaused;

            if (isFocusActive || isBreakActive)
            {
                _activeSecondsSinceStageStart = 0;
                _totalActiveUnfocusedSeconds = 0;
                _initialReminderSent = false;
                return;
            }

            // Do not accumulate until the user has performed at least one input action
            if (_lastInputAtMs <= 0)
            {
                return;
            }

            long now = customNowMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long idleSec = (now - _lastInputAtMs) / 1000;

            int idleThreshold = Math.Max(5, _settings.FocusReminderIdleThresholdSeconds);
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

        if (shouldNotify)
        {
            try
            {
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
            _lastInputAtMs = 0;
        }
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            SetSessionLocked(true);
        }
        else if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.ConsoleConnect)
        {
            SetSessionLocked(false);
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            SetSessionLocked(true);
        }
        else if (e.Mode == PowerModes.Resume)
        {
            SetSessionLocked(false);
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

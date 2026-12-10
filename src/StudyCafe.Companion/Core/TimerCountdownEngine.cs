using System.Windows.Threading;

namespace StudyCafe.Companion.Core;

public sealed class TimerCountdownEngine
{
    private enum EngineMode
    {
        SignedOut,
        SigningIn,
        LeftTable,
        Table,
    }

    private readonly DispatcherTimer? _timer;
    private readonly object _lock = new();

    private EngineMode _mode = EngineMode.SignedOut;
    private string _tablePhase = "idle";
    private int _durationSec = 25 * 60;
    private long? _phaseStartedAtMs;
    private long? _pausedAtMs;
    private int _pausedTotalSec;
    private int _participants;
    private long? _leftTableAtMs;
    private long _nonFocusSinceMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private long _serverOffsetMs;

    public event Action<string, string, int, bool>? StateChanged;

    public TimerCountdownEngine(bool startTimer = true)
    {
        if (startTimer)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (_, _) => Tick();
            _timer.Start();
        }
    }

    public void RecordServerNow(long serverNowMs, long? localNowMsOverride = null)
    {
        long localNow = localNowMsOverride ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_lock)
        {
            _serverOffsetMs = serverNowMs - localNow;
        }
    }

    public void SetSignedOut(long? localNowMsOverride = null)
    {
        lock (_lock)
        {
            _mode = EngineMode.SignedOut;
            _tablePhase = "idle";
            _phaseStartedAtMs = null;
            _pausedAtMs = null;
            _pausedTotalSec = 0;
            _participants = 0;
            _leftTableAtMs = null;
        }
        Tick(localNowMsOverride);
    }

    public void SetSigningIn(long? localNowMsOverride = null)
    {
        lock (_lock)
        {
            _mode = EngineMode.SigningIn;
            _participants = 0;
        }
        Tick(localNowMsOverride);
    }

    public void HandleNotSeated(long? localNowMsOverride = null)
    {
        long localNow = localNowMsOverride ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_lock)
        {
            long serverNow = localNow + _serverOffsetMs;
            if (_mode != EngineMode.LeftTable)
            {
                _mode = EngineMode.LeftTable;
                _leftTableAtMs ??= _nonFocusSinceMs <= serverNow ? _nonFocusSinceMs : serverNow;
            }
            _tablePhase = "idle";
            _phaseStartedAtMs = null;
            _pausedAtMs = null;
            _pausedTotalSec = 0;
            _participants = 0;
        }
        Tick(localNow);
    }

    public void HandleLeaveTable(long? leftTableAtServerMs = null, long? localNowMsOverride = null)
    {
        long localNow = localNowMsOverride ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_lock)
        {
            long serverNow = localNow + _serverOffsetMs;
            long leaveMs = leftTableAtServerMs ?? serverNow;
            if (leaveMs > serverNow) leaveMs = serverNow;

            _mode = EngineMode.LeftTable;
            _tablePhase = "idle";
            _phaseStartedAtMs = null;
            _pausedAtMs = null;
            _pausedTotalSec = 0;
            _participants = 0;
            _leftTableAtMs = leaveMs;
            _nonFocusSinceMs = leaveMs;
        }
        Tick(localNow);
    }

    public void ApplyTableRow(SupabaseTableRow row, int? participantCount = null, long? localNowMsOverride = null)
    {
        long localNow = localNowMsOverride ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_lock)
        {
            if (row.ServerNow.HasValue)
            {
                _serverOffsetMs = row.ServerNow.Value.ToUnixTimeMilliseconds() - localNow;
            }

            long serverNow = localNow + _serverOffsetMs;
            string previousPhase = _mode == EngineMode.Table ? _tablePhase : "idle";

            _mode = EngineMode.Table;
            _tablePhase = string.IsNullOrWhiteSpace(row.Phase) ? "idle" : row.Phase;
            _durationSec = row.PhaseDurationSec is > 0
                ? row.PhaseDurationSec.Value
                : (row.WorkMinutes > 0 ? row.WorkMinutes : 25) * 60;
            _phaseStartedAtMs = row.PhaseStartedAt?.ToUnixTimeMilliseconds();
            _pausedAtMs = row.PausedAt?.ToUnixTimeMilliseconds();
            _pausedTotalSec = Math.Max(0, row.PausedTotalSec);
            _leftTableAtMs = null;

            if (_tablePhase is "work" or "break")
            {
                if (_phaseStartedAtMs.HasValue)
                {
                    _nonFocusSinceMs = _phaseStartedAtMs.Value + ((long)_durationSec + _pausedTotalSec) * 1000L;
                }
            }
            else if (previousPhase is "work" or "break")
            {
                _nonFocusSinceMs = serverNow;
            }

            if (participantCount.HasValue)
            {
                _participants = Math.Max(0, participantCount.Value);
            }
        }
        Tick(localNow);
    }

    public void SetParticipantCount(int count, long? localNowMsOverride = null)
    {
        lock (_lock)
        {
            _participants = Math.Max(0, count);
        }
        Tick(localNowMsOverride);
    }

    public void Tick(long? localNowMsOverride = null)
    {
        EngineMode mode;
        string tablePhase;
        int durationSec;
        long? phaseStartedAtMs;
        long? pausedAtMs;
        int pausedTotalSec;
        int participants;
        long? leftTableAtMs;
        long nonFocusSinceMs;
        long serverOffsetMs;

        lock (_lock)
        {
            mode = _mode;
            tablePhase = _tablePhase;
            durationSec = _durationSec;
            phaseStartedAtMs = _phaseStartedAtMs;
            pausedAtMs = _pausedAtMs;
            pausedTotalSec = _pausedTotalSec;
            participants = _participants;
            leftTableAtMs = _leftTableAtMs;
            nonFocusSinceMs = _nonFocusSinceMs;
            serverOffsetMs = _serverOffsetMs;
        }

        if (mode == EngineMode.SignedOut)
        {
            StateChanged?.Invoke("Sign in", "signed_out", 0, false);
            return;
        }

        if (mode == EngineMode.SigningIn)
        {
            StateChanged?.Invoke("Signing in...", "signing_in", 0, false);
            return;
        }

        long localNow = localNowMsOverride ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long serverNow = localNow + serverOffsetMs;

        if (mode == EngineMode.LeftTable)
        {
            long leaveTime = leftTableAtMs ?? nonFocusSinceMs;
            if (leaveTime > serverNow) leaveTime = serverNow;
            int elapsedSec = (int)Math.Max(0, (serverNow - leaveTime) / 1000);
            StateChanged?.Invoke(FormatSeconds(elapsedSec), "left_table", 0, false);
            return;
        }

        // Seated at a table: compute timer state matching study-cafe-3 roomEngine.ts
        if (tablePhase == "work" && phaseStartedAtMs.HasValue)
        {
            bool isPaused = pausedAtMs.HasValue;
            long effectiveNow = isPaused ? pausedAtMs!.Value : serverNow;
            int elapsedSec = Math.Max(0, (int)Math.Floor((effectiveNow - phaseStartedAtMs.Value) / 1000.0) - pausedTotalSec);

            if (isPaused)
            {
                int remainingSec = Math.Max(0, durationSec - elapsedSec);
                StateChanged?.Invoke(FormatSeconds(remainingSec), "work", participants, true);
                return;
            }

            if (elapsedSec >= durationSec)
            {
                int overtimeSec = elapsedSec - durationSec;
                string formatted = overtimeSec == 0 ? "00:00" : $"+{FormatSeconds(overtimeSec)}";
                StateChanged?.Invoke(formatted, "work_overtime", participants, false);
                return;
            }

            int remaining = durationSec - elapsedSec;
            StateChanged?.Invoke(FormatSeconds(remaining), "work", participants, false);
            return;
        }

        if (tablePhase == "break" && phaseStartedAtMs.HasValue)
        {
            int elapsedSec = Math.Max(0, (int)Math.Floor((serverNow - phaseStartedAtMs.Value) / 1000.0) - pausedTotalSec);
            if (elapsedSec >= durationSec)
            {
                int postBreakSec = elapsedSec - durationSec;
                StateChanged?.Invoke(FormatSeconds(postBreakSec), "break_ended", participants, false);
                return;
            }

            int remaining = durationSec - elapsedSec;
            StateChanged?.Invoke(FormatSeconds(remaining), "break", participants, false);
            return;
        }

        // Table is idle: red timer counts elapsed non-focus time
        long idleStart = nonFocusSinceMs;
        if (idleStart > serverNow) idleStart = serverNow;
        int idleSec = (int)Math.Max(0, (serverNow - idleStart) / 1000);
        StateChanged?.Invoke(FormatSeconds(idleSec), "break_ended", participants, false);
    }

    private static string FormatSeconds(int totalSec)
    {
        int safe = Math.Max(0, totalSec);
        int mins = safe / 60;
        int secs = safe % 60;
        if (mins >= 60)
        {
            int hrs = mins / 60;
            mins %= 60;
            return $"{hrs}:{mins:D2}:{secs:D2}";
        }
        return $"{mins:D2}:{secs:D2}";
    }
}

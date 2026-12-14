using StudyCafe.Companion.Core;

namespace StudyCafe.Companion.Tests;

public class FocusReminderTests
{
    [Fact]
    public void FocusReminderEngine_TriggersInitialReminder_AfterFiveMinutesOfActiveUsage()
    {
        var settings = new AppSettings
        {
            FocusReminderEnabled = true,
            FocusReminderInitialMinutes = 5,
            FocusReminderRepeatMinutes = 2,
            FocusReminderIdleThresholdSeconds = 60
        };

        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<int>();
        engine.ReminderTriggered += mins => triggeredNotifications.Add(mins);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        engine.RecordInput(time);

        // Simulate 300 seconds (5 minutes) of continuous active usage
        for (int i = 0; i < 300; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Single(triggeredNotifications);
        Assert.Equal(5, triggeredNotifications[0]);
        Assert.True(engine.InitialReminderSent);
        Assert.Equal(0, engine.ActiveSecondsSinceStageStart);
        Assert.Equal(300, engine.TotalActiveUnfocusedSeconds);
    }

    [Fact]
    public void FocusReminderEngine_TriggersRepeatReminders_EveryTwoMinutesOfActiveUsage()
    {
        var settings = new AppSettings
        {
            FocusReminderEnabled = true,
            FocusReminderInitialMinutes = 5,
            FocusReminderRepeatMinutes = 2,
            FocusReminderIdleThresholdSeconds = 60
        };

        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<int>();
        engine.ReminderTriggered += mins => triggeredNotifications.Add(mins);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        engine.RecordInput(time);

        // 300s -> initial reminder at 5 minutes
        for (int i = 0; i < 300; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Single(triggeredNotifications);
        Assert.Equal(5, triggeredNotifications[0]);

        // Another 120s -> repeat reminder at 7 minutes (420s total)
        for (int i = 0; i < 120; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Equal(2, triggeredNotifications.Count);
        Assert.Equal(7, triggeredNotifications[1]);

        // Another 120s -> repeat reminder at 9 minutes (540s total)
        for (int i = 0; i < 120; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Equal(3, triggeredNotifications.Count);
        Assert.Equal(9, triggeredNotifications[2]);
    }

    [Fact]
    public void FocusReminderEngine_PausesCounter_WhenUserIsIdle()
    {
        var settings = new AppSettings
        {
            FocusReminderEnabled = true,
            FocusReminderInitialMinutes = 5,
            FocusReminderRepeatMinutes = 2,
            FocusReminderIdleThresholdSeconds = 60
        };

        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<int>();
        engine.ReminderTriggered += mins => triggeredNotifications.Add(mins);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        engine.RecordInput(time);

        // 100 seconds of active usage
        for (int i = 0; i < 100; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Equal(100, engine.ActiveSecondsSinceStageStart);

        // User goes AFK: time advances by 300 seconds (5 minutes) without input
        for (int i = 0; i < 300; i++)
        {
            time += 1000;
            // No RecordInput!
            engine.Tick(time);
        }

        // Active seconds should have paused at 100 + 60s idle allowance = 160s, and NO reminder sent
        Assert.Empty(triggeredNotifications);
        Assert.Equal(160, engine.ActiveSecondsSinceStageStart);

        // User returns and continues active usage for another 140 seconds
        for (int i = 0; i < 140; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        // 160 + 140 = 300s -> hits the 5 minute threshold!
        Assert.Single(triggeredNotifications);
        Assert.Equal(5, triggeredNotifications[0]);
    }

    [Fact]
    public void FocusReminderEngine_DoesNotAccumulate_WhenFocusTimerIsActive()
    {
        var settings = new AppSettings
        {
            FocusReminderEnabled = true,
            FocusReminderInitialMinutes = 5,
            FocusReminderRepeatMinutes = 2,
            FocusReminderIdleThresholdSeconds = 60
        };

        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<int>();
        engine.ReminderTriggered += mins => triggeredNotifications.Add(mins);

        // Focus timer is running
        engine.UpdateTimerState("work", isPaused: false);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (int i = 0; i < 600; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Empty(triggeredNotifications);
        Assert.Equal(0, engine.ActiveSecondsSinceStageStart);
        Assert.Equal(0, engine.TotalActiveUnfocusedSeconds);
    }

    [Fact]
    public void FocusReminderEngine_DoesNotAccumulate_WhenBreakTimerIsActive()
    {
        var settings = new AppSettings
        {
            FocusReminderEnabled = true,
            FocusReminderInitialMinutes = 5,
            FocusReminderRepeatMinutes = 2,
            FocusReminderIdleThresholdSeconds = 60
        };

        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<int>();
        engine.ReminderTriggered += mins => triggeredNotifications.Add(mins);

        // Break timer is running
        engine.UpdateTimerState("break", isPaused: false);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (int i = 0; i < 600; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Empty(triggeredNotifications);
        Assert.Equal(0, engine.ActiveSecondsSinceStageStart);
        Assert.Equal(0, engine.TotalActiveUnfocusedSeconds);
    }

    [Fact]
    public void FocusReminderEngine_ResetsAccumulation_WhenFocusStarts()
    {
        var settings = new AppSettings
        {
            FocusReminderEnabled = true,
            FocusReminderInitialMinutes = 5,
            FocusReminderRepeatMinutes = 2,
            FocusReminderIdleThresholdSeconds = 60
        };

        var engine = new FocusReminderEngine(settings, startTimer: false);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        engine.RecordInput(time);

        for (int i = 0; i < 200; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Equal(200, engine.ActiveSecondsSinceStageStart);

        // User starts Pomodoro timer
        engine.UpdateTimerState("work", isPaused: false);

        Assert.Equal(0, engine.ActiveSecondsSinceStageStart);
        Assert.Equal(0, engine.TotalActiveUnfocusedSeconds);
        Assert.False(engine.InitialReminderSent);
    }

    [Fact]
    public void FocusReminderEngine_Accumulates_WhenBreakEnded()
    {
        var settings = new AppSettings
        {
            FocusReminderEnabled = true,
            FocusReminderInitialMinutes = 5,
            FocusReminderRepeatMinutes = 2,
            FocusReminderIdleThresholdSeconds = 60
        };

        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<int>();
        engine.ReminderTriggered += mins => triggeredNotifications.Add(mins);

        // Break ended (red timer counting)
        engine.UpdateTimerState("break_ended", isPaused: false);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        engine.RecordInput(time);

        for (int i = 0; i < 300; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Single(triggeredNotifications);
        Assert.Equal(5, triggeredNotifications[0]);
    }

    [Fact]
    public void FocusReminderEngine_Accumulates_WhenFocusTimerIsPaused()
    {
        var settings = new AppSettings
        {
            FocusReminderEnabled = true,
            FocusReminderInitialMinutes = 5,
            FocusReminderRepeatMinutes = 2,
            FocusReminderIdleThresholdSeconds = 60
        };

        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<int>();
        engine.ReminderTriggered += mins => triggeredNotifications.Add(mins);

        // Focus timer is paused (user is not focusing)
        engine.UpdateTimerState("work", isPaused: true);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        engine.RecordInput(time);

        for (int i = 0; i < 300; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Single(triggeredNotifications);
        Assert.Equal(5, triggeredNotifications[0]);
    }

    [Fact]
    public void FocusReminderEngine_Pauses_WhenSessionLocked()
    {
        var settings = new AppSettings
        {
            FocusReminderEnabled = true,
            FocusReminderInitialMinutes = 5,
            FocusReminderRepeatMinutes = 2,
            FocusReminderIdleThresholdSeconds = 60
        };

        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<int>();
        engine.ReminderTriggered += mins => triggeredNotifications.Add(mins);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        engine.RecordInput(time);

        for (int i = 0; i < 150; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Equal(150, engine.ActiveSecondsSinceStageStart);

        // Lock session (e.g. Win+L)
        engine.SetSessionLocked(true);

        for (int i = 0; i < 300; i++)
        {
            time += 1000;
            engine.Tick(time);
        }

        // Must still be 150 and no reminder
        Assert.Equal(150, engine.ActiveSecondsSinceStageStart);
        Assert.Empty(triggeredNotifications);

        // Unlock session
        engine.SetSessionLocked(false);
        for (int i = 0; i < 150; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        // 150 + 150 = 300 -> reminder triggers
        Assert.Single(triggeredNotifications);
        Assert.Equal(5, triggeredNotifications[0]);
    }

    [Fact]
    public void FocusReminderEngine_DoesNotAccumulate_WhenDisabled()
    {
        var settings = new AppSettings
        {
            FocusReminderEnabled = false,
            FocusReminderInitialMinutes = 5,
            FocusReminderRepeatMinutes = 2,
            FocusReminderIdleThresholdSeconds = 60
        };

        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<int>();
        engine.ReminderTriggered += mins => triggeredNotifications.Add(mins);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        engine.RecordInput(time);

        for (int i = 0; i < 600; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Empty(triggeredNotifications);
        Assert.Equal(0, engine.ActiveSecondsSinceStageStart);
    }

    [Fact]
    public void FocusReminderEngine_DoesNotAccumulate_BeforeFirstInputRecorded()
    {
        var settings = new AppSettings
        {
            FocusReminderEnabled = true,
            FocusReminderInitialMinutes = 5,
            FocusReminderRepeatMinutes = 2,
            FocusReminderIdleThresholdSeconds = 60
        };

        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<int>();
        engine.ReminderTriggered += mins => triggeredNotifications.Add(mins);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // 300 ticks with zero user input ever recorded
        for (int i = 0; i < 300; i++)
        {
            time += 1000;
            engine.Tick(time);
        }

        Assert.Empty(triggeredNotifications);
        Assert.Equal(0, engine.ActiveSecondsSinceStageStart);
    }

    [Fact]
    public void AppSettings_Normalize_FixesInvalidOrMissingValues()
    {
        var settings = new AppSettings
        {
            WebUrl = "",
            AuthCallbackPort = -1,
            FocusReminderInitialMinutes = 0,
            FocusReminderRepeatMinutes = -5,
            FocusReminderIdleThresholdSeconds = -10
        };

        settings.Normalize();

        Assert.Equal("https://thestudycafe.vercel.app", settings.WebUrl);
        Assert.Equal(47800, settings.AuthCallbackPort);
        Assert.Equal(5, settings.FocusReminderInitialMinutes);
        Assert.Equal(2, settings.FocusReminderRepeatMinutes);
        Assert.Equal(60, settings.FocusReminderIdleThresholdSeconds);
    }

    [Fact]
    public void FocusReminderEngine_UpdateSettings_AppliesNewIntervalsDynamically()
    {
        var settings = new AppSettings
        {
            FocusReminderEnabled = true,
            FocusReminderInitialMinutes = 5,
            FocusReminderRepeatMinutes = 2,
            FocusReminderIdleThresholdSeconds = 60
        };

        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<int>();
        engine.ReminderTriggered += mins => triggeredNotifications.Add(mins);

        // Dynamically update settings to 1 minute initial trigger (for quick testing)
        var updated = new AppSettings
        {
            FocusReminderEnabled = true,
            FocusReminderInitialMinutes = 1,
            FocusReminderRepeatMinutes = 1,
            FocusReminderIdleThresholdSeconds = 60
        };
        engine.UpdateSettings(updated);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        engine.RecordInput(time);

        // 60 seconds of active usage should now trigger at 1 minute!
        for (int i = 0; i < 60; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Single(triggeredNotifications);
        Assert.Equal(1, triggeredNotifications[0]);
    }

    [Fact]
    public void FocusReminderEngine_UsesSystemIdleFallback_AndRequestsHookRecovery_WhenHooksSilent()
    {
        var settings = new AppSettings
        {
            FocusReminderEnabled = true,
            FocusReminderInitialMinutes = 1,
            FocusReminderRepeatMinutes = 1,
            FocusReminderIdleThresholdSeconds = 60
        };

        // Simulate OS GetLastInputInfo reporting fresh user input (500ms ago) while low-level hooks never fire
        var engine = new FocusReminderEngine(settings, startTimer: false, getSystemIdleMs: () => 500);
        var triggeredNotifications = new List<int>();
        int recoveryCount = 0;
        engine.ReminderTriggered += mins => triggeredNotifications.Add(mins);
        engine.HookRecoveryRequested += () => recoveryCount++;

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (int i = 0; i < 60; i++)
        {
            time += 1000;
            engine.Tick(time);
        }

        Assert.Single(triggeredNotifications);
        Assert.Equal(1, triggeredNotifications[0]);
        Assert.Equal(1, recoveryCount);
    }

    [Fact]
    public void FocusReminderEngine_ClearsStaleSessionLock_WhenLiveHookInputArrives()
    {
        var settings = new AppSettings
        {
            FocusReminderEnabled = true,
            FocusReminderInitialMinutes = 1,
            FocusReminderRepeatMinutes = 1,
            FocusReminderIdleThresholdSeconds = 60
        };

        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<int>();
        engine.ReminderTriggered += mins => triggeredNotifications.Add(mins);

        // Session locked and unlock event missed
        engine.SetSessionLocked(true);
        Assert.True(engine.IsSessionLocked);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (int i = 0; i < 60; i++)
        {
            time += 1000;
            engine.RecordInput(time, fromLiveHook: true);
            engine.Tick(time);
        }

        Assert.False(engine.IsSessionLocked);
        Assert.Single(triggeredNotifications);
        Assert.Equal(1, triggeredNotifications[0]);
    }

    [Fact]
    public void FocusReminderEngine_DoesNotAccumulate_DuringWorkOvertime()
    {
        var settings = new AppSettings
        {
            FocusReminderEnabled = true,
            FocusReminderInitialMinutes = 1,
            FocusReminderRepeatMinutes = 1,
            FocusReminderIdleThresholdSeconds = 60
        };

        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<int>();
        engine.ReminderTriggered += mins => triggeredNotifications.Add(mins);

        engine.UpdateTimerState("work_overtime", isPaused: false);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (int i = 0; i < 120; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Empty(triggeredNotifications);
        Assert.Equal(0, engine.ActiveSecondsSinceStageStart);
    }
}

using StudyCafe.Companion.Core;
using StudyCafe.Companion.Tray;

namespace StudyCafe.Companion.Tests;

public class FocusReminderTests
{
    private static AppSettings ImmediateTriggerSettings(
        int initialMinutes = 5,
        int[]? backoffMinutes = null,
        int preCommitMinutes = 10,
        int idleThresholdSeconds = 60,
        int breakpointPauseSeconds = 0,
        int breakpointMaxWaitSeconds = 90) => new()
        {
            FocusReminderEnabled = true,
            FocusReminderInitialMinutes = initialMinutes,
            FocusReminderRepeatMinutes = 12,
            FocusReminderBackoffMinutes = backoffMinutes ?? [12, 20, 30],
            FocusReminderPreCommitMinutes = preCommitMinutes,
            FocusReminderBreakpointPauseSeconds = breakpointPauseSeconds,
            FocusReminderBreakpointMaxWaitSeconds = breakpointMaxWaitSeconds,
            FocusReminderIdleThresholdSeconds = idleThresholdSeconds,
        };

    [Fact]
    public void FocusReminderEngine_TriggersInitialReminder_AfterFiveMinutesOfActiveUsage()
    {
        var settings = ImmediateTriggerSettings();
        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<FocusReminderTrigger>();
        engine.ReminderTriggered += trigger => triggeredNotifications.Add(trigger);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        engine.RecordInput(time);

        for (int i = 0; i < 300; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Single(triggeredNotifications);
        Assert.Equal(5, triggeredNotifications[0].TotalActiveUnfocusedMinutes);
        Assert.Equal(1, triggeredNotifications[0].ReminderNumber);
        Assert.True(engine.InitialReminderSent);
        Assert.Equal(0, engine.ActiveSecondsSinceStageStart);
        Assert.Equal(300, engine.TotalActiveUnfocusedSeconds);
    }

    [Fact]
    public void FocusReminderEngine_UsesExpandingBackoff_InsteadOfFlatSpam()
    {
        // 5m -> +12m (17m) -> +20m (37m) -> +30m (67m) -> +30m (97m)
        var settings = ImmediateTriggerSettings(initialMinutes: 5, backoffMinutes: [12, 20, 30]);
        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggered = new List<FocusReminderTrigger>();
        engine.ReminderTriggered += t => triggered.Add(t);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        engine.RecordInput(time);

        void AdvanceActiveSeconds(int seconds)
        {
            for (int i = 0; i < seconds; i++)
            {
                time += 1000;
                engine.RecordInput(time);
                engine.Tick(time);
            }
        }

        AdvanceActiveSeconds(5 * 60);
        Assert.Single(triggered);
        Assert.Equal(5, triggered[0].TotalActiveUnfocusedMinutes);

        // 11 minutes later -> still shouldn't have fired yet
        AdvanceActiveSeconds(11 * 60);
        Assert.Single(triggered);

        // 12th minute -> fires #2 at 17m total
        AdvanceActiveSeconds(60);
        Assert.Equal(2, triggered.Count);
        Assert.Equal(17, triggered[1].TotalActiveUnfocusedMinutes);
        Assert.Equal(2, triggered[1].ReminderNumber);

        // +20m -> fires #3 at 37m total
        AdvanceActiveSeconds(20 * 60);
        Assert.Equal(3, triggered.Count);
        Assert.Equal(37, triggered[2].TotalActiveUnfocusedMinutes);

        // +30m -> fires #4 at 67m total
        AdvanceActiveSeconds(30 * 60);
        Assert.Equal(4, triggered.Count);
        Assert.Equal(67, triggered[3].TotalActiveUnfocusedMinutes);
    }

    [Fact]
    public void FocusReminderEngine_DefersUntilInputPauseBreakpoint()
    {
        var settings = ImmediateTriggerSettings(
            initialMinutes: 1,
            breakpointPauseSeconds: 6,
            breakpointMaxWaitSeconds: 90);

        nint activeWindow = 0x1001;
        var engine = new FocusReminderEngine(
            settings,
            startTimer: false,
            getForegroundWindow: () => activeWindow);

        var triggered = new List<FocusReminderTrigger>();
        engine.ReminderTriggered += t => triggered.Add(t);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        engine.RecordInput(time);

        // User is actively typing continuously for 60s -> hits threshold, enters breakpoint wait
        for (int i = 0; i < 60; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Empty(triggered);
        Assert.True(engine.IsAwaitingBreakpoint);

        // Still actively typing for 5 more seconds -> does not interrupt mid-action
        for (int i = 0; i < 5; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }
        Assert.Empty(triggered);

        // User pauses typing for 6 seconds -> natural breakpoint fires check-in!
        for (int i = 0; i < 6; i++)
        {
            time += 1000;
            engine.Tick(time);
        }

        Assert.Single(triggered);
        Assert.False(engine.IsAwaitingBreakpoint);
    }

    [Fact]
    public void FocusReminderEngine_FiresImmediatelyOnForegroundWindowSwitchBreakpoint()
    {
        var settings = ImmediateTriggerSettings(
            initialMinutes: 1,
            breakpointPauseSeconds: 6,
            breakpointMaxWaitSeconds: 90);

        nint activeWindow = 0x1001;
        var engine = new FocusReminderEngine(
            settings,
            startTimer: false,
            getForegroundWindow: () => activeWindow);

        var triggered = new List<FocusReminderTrigger>();
        engine.ReminderTriggered += t => triggered.Add(t);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        engine.RecordInput(time);

        for (int i = 0; i < 60; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Empty(triggered);
        Assert.True(engine.IsAwaitingBreakpoint);

        // User switches foreground window/app -> natural task boundary triggers immediately
        activeWindow = 0x2002;
        time += 1000;
        engine.RecordInput(time);
        engine.Tick(time);

        Assert.Single(triggered);
        Assert.False(engine.IsAwaitingBreakpoint);
    }

    [Fact]
    public void FocusReminderEngine_FiresWhenBreakpointMaxWaitReached()
    {
        var settings = ImmediateTriggerSettings(
            initialMinutes: 1,
            breakpointPauseSeconds: 6,
            breakpointMaxWaitSeconds: 10);

        nint activeWindow = 0x1001;
        var engine = new FocusReminderEngine(
            settings,
            startTimer: false,
            getForegroundWindow: () => activeWindow);

        var triggered = new List<FocusReminderTrigger>();
        engine.ReminderTriggered += t => triggered.Add(t);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        engine.RecordInput(time);

        // 60s threshold + 9s continuous typing -> still waiting
        for (int i = 0; i < 69; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }
        Assert.Empty(triggered);

        // 10th wait second -> max wait cap fires check-in
        time += 1000;
        engine.RecordInput(time);
        engine.Tick(time);

        Assert.Single(triggered);
    }

    [Fact]
    public void FocusReminderEngine_PreCommitment_SilencesPingsCountsDownAndAutoOpens()
    {
        var settings = ImmediateTriggerSettings(initialMinutes: 1, preCommitMinutes: 2);
        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggered = new List<FocusReminderTrigger>();
        var preCommitUpdates = new List<int?>();
        int completedCount = 0;

        engine.ReminderTriggered += t => triggered.Add(t);
        engine.PreCommitmentChanged += rem => preCommitUpdates.Add(rem);
        engine.PreCommitmentCompleted += () => completedCount++;

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        engine.RecordInput(time);

        // User chooses "Finish up (2m) -> Open Cafe"
        engine.StartPreCommitment(minutes: 2);
        Assert.True(engine.IsPreCommitActive);
        Assert.Equal(120, engine.PreCommitRemainingSeconds);
        Assert.Equal(120, preCommitUpdates[^1]);

        // Tick 119 seconds -> no reminder spam, countdown decrements cleanly
        for (int i = 0; i < 119; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Empty(triggered);
        Assert.Equal(0, completedCount);
        Assert.Equal(1, engine.PreCommitRemainingSeconds);

        // Final second -> completes and fires auto-open event!
        time += 1000;
        engine.RecordInput(time);
        engine.Tick(time);

        Assert.Empty(triggered);
        Assert.Equal(1, completedCount);
        Assert.False(engine.IsPreCommitActive);
        Assert.Null(preCommitUpdates[^1]);
    }

    [Fact]
    public void FocusReminderEngine_PreCommitment_CancelsAutomatically_WhenFocusStartsEarly()
    {
        var settings = ImmediateTriggerSettings(preCommitMinutes: 10);
        var engine = new FocusReminderEngine(settings, startTimer: false);
        int completedCount = 0;
        int? lastCountdown = -1;

        engine.PreCommitmentChanged += rem => lastCountdown = rem;
        engine.PreCommitmentCompleted += () => completedCount++;

        engine.StartPreCommitment(minutes: 10);
        Assert.True(engine.IsPreCommitActive);

        // User starts focusing early
        engine.UpdateTimerState("work", isPaused: false);

        Assert.False(engine.IsPreCommitActive);
        Assert.Null(lastCountdown);
        Assert.Equal(0, completedCount);
    }

    [Fact]
    public void FocusReminderEngine_PausesCounter_WhenUserIsIdle()
    {
        var settings = ImmediateTriggerSettings();
        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<FocusReminderTrigger>();
        engine.ReminderTriggered += t => triggeredNotifications.Add(t);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        engine.RecordInput(time);

        for (int i = 0; i < 100; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Equal(100, engine.ActiveSecondsSinceStageStart);

        for (int i = 0; i < 300; i++)
        {
            time += 1000;
            engine.Tick(time);
        }

        Assert.Empty(triggeredNotifications);
        Assert.Equal(160, engine.ActiveSecondsSinceStageStart);

        for (int i = 0; i < 140; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Single(triggeredNotifications);
        Assert.Equal(5, triggeredNotifications[0].TotalActiveUnfocusedMinutes);
    }

    [Fact]
    public void FocusReminderEngine_DoesNotAccumulate_WhenFocusTimerIsActive()
    {
        var settings = ImmediateTriggerSettings();
        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<FocusReminderTrigger>();
        engine.ReminderTriggered += t => triggeredNotifications.Add(t);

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
        var settings = ImmediateTriggerSettings();
        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<FocusReminderTrigger>();
        engine.ReminderTriggered += t => triggeredNotifications.Add(t);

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
        var settings = ImmediateTriggerSettings();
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

        engine.UpdateTimerState("work", isPaused: false);

        Assert.Equal(0, engine.ActiveSecondsSinceStageStart);
        Assert.Equal(0, engine.TotalActiveUnfocusedSeconds);
        Assert.False(engine.InitialReminderSent);
    }

    [Fact]
    public void FocusReminderEngine_Accumulates_WhenBreakEnded()
    {
        var settings = ImmediateTriggerSettings();
        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<FocusReminderTrigger>();
        engine.ReminderTriggered += t => triggeredNotifications.Add(t);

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
        Assert.Equal(5, triggeredNotifications[0].TotalActiveUnfocusedMinutes);
    }

    [Fact]
    public void FocusReminderEngine_Accumulates_WhenFocusTimerIsPaused()
    {
        var settings = ImmediateTriggerSettings();
        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<FocusReminderTrigger>();
        engine.ReminderTriggered += t => triggeredNotifications.Add(t);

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
        Assert.Equal(5, triggeredNotifications[0].TotalActiveUnfocusedMinutes);
    }

    [Fact]
    public void FocusReminderEngine_Pauses_WhenSessionLocked()
    {
        var settings = ImmediateTriggerSettings();
        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<FocusReminderTrigger>();
        engine.ReminderTriggered += t => triggeredNotifications.Add(t);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        engine.RecordInput(time);

        for (int i = 0; i < 150; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Equal(150, engine.ActiveSecondsSinceStageStart);

        engine.SetSessionLocked(true);

        for (int i = 0; i < 300; i++)
        {
            time += 1000;
            engine.Tick(time);
        }

        Assert.Equal(150, engine.ActiveSecondsSinceStageStart);
        Assert.Empty(triggeredNotifications);

        engine.SetSessionLocked(false);
        for (int i = 0; i < 150; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Single(triggeredNotifications);
        Assert.Equal(5, triggeredNotifications[0].TotalActiveUnfocusedMinutes);
    }

    [Fact]
    public void FocusReminderEngine_DoesNotAccumulate_WhenDisabled()
    {
        var settings = ImmediateTriggerSettings();
        settings.FocusReminderEnabled = false;

        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<FocusReminderTrigger>();
        engine.ReminderTriggered += t => triggeredNotifications.Add(t);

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
        var settings = ImmediateTriggerSettings();
        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<FocusReminderTrigger>();
        engine.ReminderTriggered += t => triggeredNotifications.Add(t);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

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
            FocusReminderBackoffMinutes = [],
            FocusReminderPreCommitMinutes = 0,
            FocusReminderBreakpointPauseSeconds = -2,
            FocusReminderBreakpointMaxWaitSeconds = 0,
            FocusReminderIdleThresholdSeconds = -10
        };

        settings.Normalize();

        Assert.Equal("https://thestudycafe.vercel.app", settings.WebUrl);
        Assert.Equal(47800, settings.AuthCallbackPort);
        Assert.Equal(5, settings.FocusReminderInitialMinutes);
        Assert.Equal(12, settings.FocusReminderRepeatMinutes);
        Assert.Equal([12, 20, 30], settings.FocusReminderBackoffMinutes);
        Assert.Equal(10, settings.FocusReminderPreCommitMinutes);
        Assert.Equal(6, settings.FocusReminderBreakpointPauseSeconds);
        Assert.Equal(90, settings.FocusReminderBreakpointMaxWaitSeconds);
        Assert.Equal(60, settings.FocusReminderIdleThresholdSeconds);
    }

    [Fact]
    public void FocusReminderEngine_UpdateSettings_AppliesNewIntervalsDynamically()
    {
        var settings = ImmediateTriggerSettings();
        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<FocusReminderTrigger>();
        engine.ReminderTriggered += t => triggeredNotifications.Add(t);

        var updated = ImmediateTriggerSettings(initialMinutes: 1, backoffMinutes: [1]);
        engine.UpdateSettings(updated);

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        engine.RecordInput(time);

        for (int i = 0; i < 60; i++)
        {
            time += 1000;
            engine.RecordInput(time);
            engine.Tick(time);
        }

        Assert.Single(triggeredNotifications);
        Assert.Equal(1, triggeredNotifications[0].TotalActiveUnfocusedMinutes);
    }

    [Fact]
    public void FocusReminderEngine_UsesSystemIdleFallback_AndRequestsHookRecovery_WhenHooksSilent()
    {
        var settings = ImmediateTriggerSettings(initialMinutes: 1, backoffMinutes: [1]);

        var engine = new FocusReminderEngine(settings, startTimer: false, getSystemIdleMs: () => 500);
        var triggeredNotifications = new List<FocusReminderTrigger>();
        int recoveryCount = 0;
        engine.ReminderTriggered += t => triggeredNotifications.Add(t);
        engine.HookRecoveryRequested += () => recoveryCount++;

        long time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (int i = 0; i < 60; i++)
        {
            time += 1000;
            engine.Tick(time);
        }

        Assert.Single(triggeredNotifications);
        Assert.Equal(1, triggeredNotifications[0].TotalActiveUnfocusedMinutes);
        Assert.Equal(1, recoveryCount);
    }

    [Fact]
    public void FocusReminderEngine_ClearsStaleSessionLock_WhenLiveHookInputArrives()
    {
        var settings = ImmediateTriggerSettings(initialMinutes: 1, backoffMinutes: [1]);
        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<FocusReminderTrigger>();
        engine.ReminderTriggered += t => triggeredNotifications.Add(t);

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
        Assert.Equal(1, triggeredNotifications[0].TotalActiveUnfocusedMinutes);
    }

    [Fact]
    public void FocusReminderEngine_DoesNotAccumulate_DuringWorkOvertime()
    {
        var settings = ImmediateTriggerSettings(initialMinutes: 1);
        var engine = new FocusReminderEngine(settings, startTimer: false);
        var triggeredNotifications = new List<FocusReminderTrigger>();
        engine.ReminderTriggered += t => triggeredNotifications.Add(t);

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

    [Fact]
    public void FocusReminderPromptProvider_RotatesPrompts_AndIncludesSocialBodyDoublingCues()
    {
        var socialPrompt = FocusReminderPromptProvider.Build(
            activeMinutes: 5,
            reminderNumber: 1,
            phase: "break_ended",
            participants: 3,
            preCommitMinutes: 10);

        Assert.Contains("3 people", socialPrompt.Message);
        Assert.Equal("Open Study Cafe", socialPrompt.PrimaryButtonText);
        Assert.Equal("Open in 10 min", socialPrompt.PreCommitButtonText);

        var p1 = FocusReminderPromptProvider.Build(5, 1, "left_table", 0, 10);
        var p2 = FocusReminderPromptProvider.Build(17, 2, "left_table", 0, 10);
        var p3 = FocusReminderPromptProvider.Build(37, 3, "left_table", 0, 10);

        Assert.NotEqual(p1.Message, p2.Message);
        Assert.NotEqual(p2.Message, p3.Message);
    }

    [Fact]
    public void WindowsToastService_BuildReminderToastXml_ContainsPersistentReminderScenarioAndButtons()
    {
        var prompt = FocusReminderPromptProvider.Build(5, 1, "left_table", 0, 10);
        string xml = WindowsToastService.BuildReminderToastXml(prompt);

        Assert.Contains("scenario=\"reminder\"", xml);
        Assert.Contains("action=open_cafe", xml);
        Assert.Contains("action=precommit", xml);
        Assert.Contains("Open Study Cafe", xml);
        Assert.Contains("Open in 10 min", xml);
        Assert.DoesNotContain("appLogoOverride", xml);
    }
}

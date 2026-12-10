using System.Text.Json;
using System.Windows;
using StudyCafe.Companion.Core;
using StudyCafe.Companion.Taskbar;

namespace StudyCafe.Companion.Tests;

public class TimerTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 24, 14, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TimerEngine_StartsSignedOut()
    {
        var engine = new TimerCountdownEngine(startTimer: false);
        string? resultTime = null;
        string? resultPhase = null;

        engine.StateChanged += (time, phase, _, _) =>
        {
            resultTime = time;
            resultPhase = phase;
        };

        engine.SetSignedOut(BaseTime.ToUnixTimeMilliseconds());

        Assert.Equal("Sign in", resultTime);
        Assert.Equal("signed_out", resultPhase);
    }

    [Fact]
    public void TimerEngine_ShowsSigningInState()
    {
        var engine = new TimerCountdownEngine(startTimer: false);
        string? resultTime = null;
        string? resultPhase = null;

        engine.StateChanged += (time, phase, _, _) =>
        {
            resultTime = time;
            resultPhase = phase;
        };

        engine.SetSigningIn(BaseTime.ToUnixTimeMilliseconds());

        Assert.Equal("Signing in...", resultTime);
        Assert.Equal("signing_in", resultPhase);
    }

    [Fact]
    public void TimerEngine_Formats_WorkCountdown()
    {
        var engine = new TimerCountdownEngine(startTimer: false);
        string? resultTime = null;
        string? resultPhase = null;
        int resultParticipants = -1;
        bool resultPaused = true;

        engine.StateChanged += (time, phase, participants, isPaused) =>
        {
            resultTime = time;
            resultPhase = phase;
            resultParticipants = participants;
            resultPaused = isPaused;
        };

        engine.ApplyTableRow(new SupabaseTableRow
        {
            Id = "table-1",
            Phase = "work",
            WorkMinutes = 25,
            PhaseDurationSec = 25 * 60,
            PhaseStartedAt = BaseTime.AddSeconds(-30),
            PausedTotalSec = 0,
            ServerNow = BaseTime,
        }, participantCount: 3, localNowMsOverride: BaseTime.ToUnixTimeMilliseconds());

        Assert.Equal("24:30", resultTime);
        Assert.Equal("work", resultPhase);
        Assert.Equal(3, resultParticipants);
        Assert.False(resultPaused);
    }

    [Fact]
    public void TimerEngine_Formats_HoursMinutesSeconds()
    {
        var engine = new TimerCountdownEngine(startTimer: false);
        string? resultTime = null;

        engine.StateChanged += (time, _, _, _) => resultTime = time;

        engine.ApplyTableRow(new SupabaseTableRow
        {
            Id = "table-1",
            Phase = "work",
            PhaseDurationSec = 90 * 60,
            PhaseStartedAt = BaseTime,
            ServerNow = BaseTime,
        }, localNowMsOverride: BaseTime.ToUnixTimeMilliseconds());

        Assert.Equal("1:30:00", resultTime);
    }

    [Fact]
    public void TimerEngine_Handles_PausedWorkWithPriorPausedTotal()
    {
        var engine = new TimerCountdownEngine(startTimer: false);
        string? resultTime = null;
        string? resultPhase = null;
        bool isPausedResult = false;

        engine.StateChanged += (time, phase, _, isPaused) =>
        {
            resultTime = time;
            resultPhase = phase;
            isPausedResult = isPaused;
        };

        // Started 10 min ago, previously paused for 2 min, paused again 1 min ago -> 7 min elapsed -> 18:00 remaining
        engine.ApplyTableRow(new SupabaseTableRow
        {
            Id = "table-1",
            Phase = "work",
            PhaseDurationSec = 25 * 60,
            PhaseStartedAt = BaseTime.AddMinutes(-10),
            PausedAt = BaseTime.AddMinutes(-1),
            PausedTotalSec = 120,
            ServerNow = BaseTime,
        }, localNowMsOverride: BaseTime.ToUnixTimeMilliseconds());

        Assert.True(isPausedResult);
        Assert.Equal("work", resultPhase);
        Assert.Equal("18:00", resultTime);
    }

    [Fact]
    public void TimerEngine_Formats_WorkOvertime_WithPlusPrefix()
    {
        var engine = new TimerCountdownEngine(startTimer: false);
        string? resultTime = null;
        string? resultPhase = null;

        engine.StateChanged += (time, phase, _, _) =>
        {
            resultTime = time;
            resultPhase = phase;
        };

        // 25 min work session started 25 min 15 sec ago -> +00:15 work_overtime
        engine.ApplyTableRow(new SupabaseTableRow
        {
            Id = "table-1",
            Phase = "work",
            PhaseDurationSec = 25 * 60,
            PhaseStartedAt = BaseTime.AddSeconds(-(25 * 60 + 15)),
            ServerNow = BaseTime,
        }, localNowMsOverride: BaseTime.ToUnixTimeMilliseconds());

        Assert.Equal("+00:15", resultTime);
        Assert.Equal("work_overtime", resultPhase);
    }

    [Fact]
    public void TimerEngine_Formats_BreakCountdown()
    {
        var engine = new TimerCountdownEngine(startTimer: false);
        string? resultTime = null;
        string? resultPhase = null;

        engine.StateChanged += (time, phase, _, _) =>
        {
            resultTime = time;
            resultPhase = phase;
        };

        engine.ApplyTableRow(new SupabaseTableRow
        {
            Id = "table-1",
            Phase = "break",
            PhaseDurationSec = 5 * 60,
            PhaseStartedAt = BaseTime.AddSeconds(-30),
            ServerNow = BaseTime,
        }, localNowMsOverride: BaseTime.ToUnixTimeMilliseconds());

        Assert.Equal("04:30", resultTime);
        Assert.Equal("break", resultPhase);
    }

    [Fact]
    public void TimerEngine_CountsTimeSpentOutsideBreak_WhenBreakExpires()
    {
        var engine = new TimerCountdownEngine(startTimer: false);
        string? resultTime = null;
        string? resultPhase = null;

        engine.StateChanged += (time, phase, _, _) =>
        {
            resultTime = time;
            resultPhase = phase;
        };

        // 5 minute break started 5m30s ago -> 00:30 break_ended
        engine.ApplyTableRow(new SupabaseTableRow
        {
            Id = "table-1",
            Phase = "break",
            PhaseDurationSec = 5 * 60,
            PhaseStartedAt = BaseTime.AddSeconds(-(5 * 60 + 30)),
            ServerNow = BaseTime,
        }, localNowMsOverride: BaseTime.ToUnixTimeMilliseconds());

        Assert.Equal("00:30", resultTime);
        Assert.Equal("break_ended", resultPhase);
    }

    [Fact]
    public void TimerEngine_AppliesServerClockOffset()
    {
        var engine = new TimerCountdownEngine(startTimer: false);
        string? resultTime = null;

        engine.StateChanged += (time, _, _, _) => resultTime = time;

        // Local clock is 10 seconds behind server clock
        var serverNow = BaseTime;
        var localNow = BaseTime.AddSeconds(-10);

        engine.ApplyTableRow(new SupabaseTableRow
        {
            Id = "table-1",
            Phase = "work",
            PhaseDurationSec = 25 * 60,
            PhaseStartedAt = serverNow.AddSeconds(-60),
            ServerNow = serverNow,
        }, localNowMsOverride: localNow.ToUnixTimeMilliseconds());

        Assert.Equal("24:00", resultTime);
    }

    [Fact]
    public void TimerEngine_CountsTimeSpentAway_WhenUserLeavesTable()
    {
        var engine = new TimerCountdownEngine(startTimer: false);
        string? resultTime = null;
        string? resultPhase = null;

        engine.StateChanged += (time, phase, _, _) =>
        {
            resultTime = time;
            resultPhase = phase;
        };

        engine.HandleLeaveTable(
            leftTableAtServerMs: BaseTime.AddSeconds(-45).ToUnixTimeMilliseconds(),
            localNowMsOverride: BaseTime.ToUnixTimeMilliseconds());

        Assert.Equal("00:45", resultTime);
        Assert.Equal("left_table", resultPhase);
    }

    [Fact]
    public void TimerEngine_TransitionsFromBreakEndedBackToWork()
    {
        var engine = new TimerCountdownEngine(startTimer: false);
        string? resultTime = null;
        string? resultPhase = null;

        engine.StateChanged += (time, phase, _, _) =>
        {
            resultTime = time;
            resultPhase = phase;
        };

        engine.ApplyTableRow(new SupabaseTableRow
        {
            Id = "table-1",
            Phase = "break",
            PhaseDurationSec = 5 * 60,
            PhaseStartedAt = BaseTime.AddSeconds(-400),
            ServerNow = BaseTime,
        }, localNowMsOverride: BaseTime.ToUnixTimeMilliseconds());
        Assert.Equal("break_ended", resultPhase);

        engine.ApplyTableRow(new SupabaseTableRow
        {
            Id = "table-1",
            Phase = "work",
            PhaseDurationSec = 25 * 60,
            PhaseStartedAt = BaseTime.AddSeconds(-10),
            ServerNow = BaseTime,
        }, localNowMsOverride: BaseTime.ToUnixTimeMilliseconds());

        Assert.Equal("24:50", resultTime);
        Assert.Equal("work", resultPhase);
    }

    [Fact]
    public void SupabaseAuth_ComputesRfc7636PkceChallenge()
    {
        // RFC 7636 Appendix B test vector
        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        const string expectedChallenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

        Assert.Equal(expectedChallenge, SupabaseAuthService.ComputeCodeChallenge(verifier));
    }

    [Fact]
    public void SupabaseAuth_BuildsGoogleAuthorizeUrlAndParsesQuery()
    {
        string url = SupabaseAuthService.BuildGoogleAuthorizeUrl(
            "https://example.supabase.co/",
            "http://127.0.0.1:47800/auth/callback",
            "test-challenge");

        Assert.StartsWith("https://example.supabase.co/auth/v1/authorize?", url);
        var query = SupabaseAuthService.ParseQueryString(new Uri(url).Query);

        Assert.Equal("google", query["provider"]);
        Assert.Equal("http://127.0.0.1:47800/auth/callback", query["redirect_to"]);
        Assert.Equal("test-challenge", query["code_challenge"]);
        Assert.Equal("s256", query["code_challenge_method"]);
    }

    [Fact]
    public void SupabaseAuth_ParsesTokenResponse()
    {
        const string json = """
        {
          "access_token": "jwt-123",
          "refresh_token": "refresh-456",
          "expires_at": 1900000000,
          "user": {
            "id": "user-uuid-1",
            "email": "alice@example.com",
            "user_metadata": {
              "full_name": "Alice"
            }
          }
        }
        """;

        var session = SupabaseAuthService.ParseTokenResponse(json);

        Assert.NotNull(session);
        Assert.Equal("jwt-123", session!.AccessToken);
        Assert.Equal("refresh-456", session.RefreshToken);
        Assert.Equal(1900000000, session.ExpiresAtUnixSec);
        Assert.Equal("user-uuid-1", session.UserId);
        Assert.Equal("Alice", session.UserLabel);
    }

    [Fact]
    public void SupabaseRealtime_BuildsWebSocketUrl()
    {
        string ws = SupabaseRealtimeService.BuildRealtimeWebSocketUrl(
            "https://plwewyogjhipdazuyftq.supabase.co/",
            "sb_publishable_test");

        Assert.Equal(
            "wss://plwewyogjhipdazuyftq.supabase.co/realtime/v1/websocket?apikey=sb_publishable_test&vsn=1.0.0",
            ws);
    }

    [Fact]
    public void SupabaseRealtime_TracksPresenceStateAndDiffs()
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        using var stateDoc = JsonDocument.Parse("""
        {
          "key-a": { "metas": [{ "userId": "u1" }] },
          "key-b": { "metas": [{ "userId": "u2" }] }
        }
        """);
        SupabaseRealtimeService.ApplyPresenceState(map, stateDoc.RootElement);
        Assert.Equal(2, SupabaseRealtimeService.CountDistinctPresenceUsers(map));

        using var diffDoc = JsonDocument.Parse("""
        {
          "joins": {
            "key-c": { "metas": [{ "userId": "u3" }] },
            "key-a2": { "metas": [{ "userId": "u1" }] }
          },
          "leaves": {
            "key-b": { "metas": [{ "userId": "u2" }] }
          }
        }
        """);
        SupabaseRealtimeService.ApplyPresenceDiff(map, diffDoc.RootElement);
        // u1 (two tabs) + u3 = 2 distinct users
        Assert.Equal(2, SupabaseRealtimeService.CountDistinctPresenceUsers(map));
    }

    [Fact]
    public void TaskbarBounds_ReturnsNull_WhenTaskbarVertical()
    {
        var taskbarRect = new Rect(0, 0, 48, 1080); // vertical
        var layout = new TaskbarLayout(new Rect(0, 0, 48, 400), Array.Empty<Rect>());

        var bounds = TaskbarBounds.Calculate(nint.Zero, taskbarRect, layout, 1.0, 80);

        Assert.Null(bounds);
    }

    [Fact]
    public void TaskbarBounds_Calculates_ValidWidgetBounds()
    {
        var taskbarRect = new Rect(0, 1032, 1920, 48); // horizontal
        var cluster = new Rect(700, 1032, 400, 48);
        var trayObstacle = new Rect(1700, 1032, 220, 48);
        var layout = new TaskbarLayout(cluster, new[] { trayObstacle });

        var bounds = TaskbarBounds.Calculate(nint.Zero, taskbarRect, layout, 1.0, 90);

        Assert.NotNull(bounds);
        Assert.True(bounds.Value.Width > 0);
        Assert.True(bounds.Value.Height > 0);
        Assert.True(bounds.Value.Left + bounds.Value.Width <= 1700);
    }

    [Fact]
    public void TaskbarBounds_Calculates_RightBounds_WhenClusterNullOnCenteredTaskbar()
    {
        var taskbarRect = new Rect(0, 1032, 1920, 48);
        var trayObstacle = new Rect(1700, 1032, 220, 48);
        var leftWidgetsObstacle = new Rect(0, 1032, 160, 48);
        var layout = new TaskbarLayout(null, new[] { leftWidgetsObstacle, trayObstacle });

        var bounds = TaskbarBounds.Calculate(nint.Zero, taskbarRect, layout, 1.0, 90, centerAligned: true);

        Assert.NotNull(bounds);
        Assert.True(bounds.Value.Left >= 960);
        Assert.True(bounds.Value.Left + bounds.Value.Width <= 1700);
    }

    [Fact]
    public void TaskbarBounds_DoesNotSkipTrayObstacles_WhenClusterRightExtendsPastTrayLeft()
    {
        var taskbarRect = new Rect(0, 1368, 2560, 72);
        var cluster = new Rect(800, 1368, 1421, 72); // Right = 2221, past chevron at 2125
        var chevron = new Rect(2125, 1368, 36, 72);
        var syncIcon = new Rect(2165, 1368, 36, 72);
        var clock = new Rect(2440, 1368, 120, 72);
        var layout = new TaskbarLayout(cluster, new[] { chevron, syncIcon, clock });

        var bounds = TaskbarBounds.Calculate(nint.Zero, taskbarRect, layout, 1.5, 67, centerAligned: true);

        Assert.NotNull(bounds);
        Assert.True(bounds.Value.Left + bounds.Value.Width <= 2125);
    }

    [Fact]
    public void TaskbarLayout_IsMeasurable_FalseWhenEmpty()
    {
        var emptyLayout = new TaskbarLayout(null, Array.Empty<Rect>());
        Assert.False(emptyLayout.IsMeasurable);

        var withObstacles = new TaskbarLayout(null, new[] { new Rect(1700, 1032, 220, 48) });
        Assert.True(withObstacles.IsMeasurable);
    }

    [Fact]
    public void TaskbarLayoutProbe_NormalizeTrayIconRects_TrimsSymmetricChevronRotationOverlap()
    {
        var rects = new List<Rect>
        {
            new(2117, 1368, 76, 72),
            new(2179, 1368, 66, 72),
        };

        var normalized = TaskbarLayoutProbe.NormalizeTrayIconRects(rects);

        Assert.Equal(2131, normalized[0].Left);
        Assert.Equal(48, normalized[0].Width);
    }

    [Fact]
    public void WidgetBounds_Lerp_PreservesLargerDimensionsDuringAnimation()
    {
        var from = new WidgetBounds(2000, 0, 132, 72);
        var to = new WidgetBounds(2040, 0, 92, 72);

        var mid = WidgetBounds.Lerp(from, to, 0.5);
        Assert.Equal(2020, mid.Left);
        Assert.Equal(132, mid.Width);

        var end = WidgetBounds.Lerp(from, to, 1.0);
        Assert.Equal(2040, end.Left);
        Assert.Equal(92, end.Width);
    }

    [Theory]
    [InlineData("Windows.UI.Composition.DesktopWindowContentBridge", true)]
    [InlineData("DesktopWindowXamlSource", true)]
    [InlineData("Windows.UI.Input.InputSite.WindowClass", true)]
    [InlineData("MSTaskListWClass", false)]
    [InlineData("ReBarWindow32", false)]
    public void NativeTaskbar_IsModernTaskbarClassName_DetectsModernXamlClasses(string className, bool expected)
    {
        Assert.Equal(expected, NativeTaskbar.IsModernTaskbarClassName(className));
    }

    [Fact]
    public void BrowserLauncher_ExtractsExecutablePathFromRegistryCommand()
    {
        Assert.Equal(
            @"C:\Users\ASUS\AppData\Local\Vivaldi\Application\vivaldi.exe",
            BrowserLauncher.ExtractExecutablePath("\"C:\\Users\\ASUS\\AppData\\Local\\Vivaldi\\Application\\vivaldi.exe\" --single-argument %1"));
        Assert.Equal(
            @"C:\Tools\browser.exe",
            BrowserLauncher.ExtractExecutablePath(@"C:\Tools\browser.exe %1"));
    }

    [Fact]
    public void NativeTaskbar_IsClassicTaskbar_ReturnsFalseForInvalidHandle()
    {
        Assert.False(NativeTaskbar.IsClassicTaskbar(new nint(-1)));
    }
}

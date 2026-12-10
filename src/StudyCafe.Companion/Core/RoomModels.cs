using System.Text.Json.Serialization;

namespace StudyCafe.Companion.Core;

public sealed class SupabaseTableRow
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("code")]
    public string? Code { get; set; }

    [JsonPropertyName("phase")]
    public string Phase { get; set; } = "idle";

    [JsonPropertyName("work_minutes")]
    public int WorkMinutes { get; set; } = 25;

    [JsonPropertyName("phase_started_at")]
    public DateTimeOffset? PhaseStartedAt { get; set; }

    [JsonPropertyName("phase_duration_sec")]
    public int? PhaseDurationSec { get; set; }

    [JsonPropertyName("paused_at")]
    public DateTimeOffset? PausedAt { get; set; }

    [JsonPropertyName("paused_total_sec")]
    public int PausedTotalSec { get; set; }

    [JsonPropertyName("state_version")]
    public int StateVersion { get; set; }

    [JsonPropertyName("server_now")]
    public DateTimeOffset? ServerNow { get; set; }
}

public sealed class SupabaseTableMemberRow
{
    [JsonPropertyName("user_id")]
    public string UserId { get; set; } = "";

    [JsonPropertyName("table_id")]
    public string TableId { get; set; } = "";

    [JsonPropertyName("status")]
    public string Status { get; set; } = "active";
}

public sealed class MembershipBroadcastPayload
{
    [JsonPropertyName("event")]
    public string Event { get; set; } = "";

    [JsonPropertyName("user_id")]
    public string UserId { get; set; } = "";

    [JsonPropertyName("table_id")]
    public string? TableId { get; set; }

    [JsonPropertyName("previous_table_id")]
    public string? PreviousTableId { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("server_now")]
    public DateTimeOffset? ServerNow { get; set; }
}

public sealed class ModerationBroadcastPayload
{
    [JsonPropertyName("event")]
    public string Event { get; set; } = "";

    [JsonPropertyName("target_user_id")]
    public string? TargetUserId { get; set; }
}

public sealed class SupabaseSession
{
    [JsonPropertyName("access_token")]
    public string AccessToken { get; set; } = "";

    [JsonPropertyName("refresh_token")]
    public string RefreshToken { get; set; } = "";

    [JsonPropertyName("expires_at")]
    public long ExpiresAtUnixSec { get; set; }

    [JsonPropertyName("user_id")]
    public string UserId { get; set; } = "";

    [JsonPropertyName("email")]
    public string? Email { get; set; }

    [JsonPropertyName("display_name")]
    public string? DisplayName { get; set; }

    [JsonIgnore]
    public string UserLabel =>
        !string.IsNullOrWhiteSpace(DisplayName) ? DisplayName! :
        !string.IsNullOrWhiteSpace(Email) ? Email! :
        UserId;

    public bool IsExpiringWithin(TimeSpan margin, DateTimeOffset? now = null)
    {
        var current = now ?? DateTimeOffset.UtcNow;
        return current.ToUnixTimeSeconds() + (long)margin.TotalSeconds >= ExpiresAtUnixSec;
    }
}

public sealed record AuthStateSnapshot(
    bool IsSignedIn,
    bool IsSigningIn,
    string? UserId,
    string? UserLabel,
    string? ErrorMessage = null);

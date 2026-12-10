using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace StudyCafe.Companion.Core;

/// <summary>
/// Authenticated Supabase Realtime + PostgREST sync service for Study Cafe.
/// Connects over Phoenix Channels v1 WebSocket, listens on private channel
/// 'user:&lt;uid&gt;' for membership changes and 'table:&lt;table_id&gt;' for live
/// server-authoritative table state and presence counts (read-only).
/// </summary>
public sealed class SupabaseRealtimeService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan[] ReconnectBackoff =
    {
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromSeconds(30),
    };

    private readonly AppSettings _settings;
    private readonly SupabaseAuthService _auth;
    private readonly TimerCountdownEngine _engine;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _tableSwitchLock = new(1, 1);
    private readonly object _lifecycleLock = new();

    private CancellationTokenSource? _sessionLoopCts;
    private ClientWebSocket? _socket;
    private long _refCounter;
    private string? _connectedUserId;
    private string? _activeTableId;
    private int _lastTableStateVersion = -1;
    private readonly Dictionary<string, HashSet<string>> _presenceUsersByKey = new(StringComparer.Ordinal);
    private bool _disposed;

    public SupabaseRealtimeService(
        AppSettings settings,
        SupabaseAuthService auth,
        TimerCountdownEngine engine,
        HttpClient? httpClient = null)
    {
        _settings = settings;
        _auth = auth;
        _engine = engine;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        _auth.AuthStateChanged += OnAuthStateChanged;
        _auth.SessionRefreshed += OnSessionRefreshed;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    public async Task StartAsync()
    {
        var restored = await _auth.TryRestoreSessionAsync();
        if (!restored)
        {
            _engine.SetSignedOut();
        }
    }

    private void OnAuthStateChanged(AuthStateSnapshot snapshot)
    {
        if (_disposed) return;

        if (snapshot.IsSigningIn)
        {
            if (!snapshot.IsSignedIn)
            {
                _engine.SetSigningIn();
            }
            return;
        }

        if (!snapshot.IsSignedIn || string.IsNullOrWhiteSpace(snapshot.UserId))
        {
            StopConnectionLoop();
            _engine.SetSignedOut();
            return;
        }

        if (_connectedUserId == snapshot.UserId && _sessionLoopCts != null && !_sessionLoopCts.IsCancellationRequested)
        {
            return;
        }

        StartConnectionLoop(snapshot.UserId);
    }

    private void OnSessionRefreshed(SupabaseSession session)
    {
        if (_disposed) return;
        _ = Task.Run(() => PushAccessTokenToActiveChannelsAsync(session.AccessToken));
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (_disposed || e.Mode != PowerModes.Resume) return;

        var userId = _auth.CurrentSession?.UserId;
        if (!string.IsNullOrWhiteSpace(userId))
        {
            App.Log("[Realtime] System resumed from sleep; reconnecting and resyncing...");
            StartConnectionLoop(userId);
        }
    }

    private void StartConnectionLoop(string userId)
    {
        CancellationTokenSource cts;
        lock (_lifecycleLock)
        {
            _sessionLoopCts?.Cancel();
            _sessionLoopCts?.Dispose();
            cts = new CancellationTokenSource();
            _sessionLoopCts = cts;
            _connectedUserId = userId;
        }

        _ = Task.Run(() => ConnectionSupervisorLoopAsync(userId, cts.Token));
    }

    private void StopConnectionLoop()
    {
        lock (_lifecycleLock)
        {
            _sessionLoopCts?.Cancel();
            _sessionLoopCts?.Dispose();
            _sessionLoopCts = null;
            _connectedUserId = null;
            _activeTableId = null;
            _lastTableStateVersion = -1;
            _presenceUsersByKey.Clear();
        }
    }

    private async Task ConnectionSupervisorLoopAsync(string userId, CancellationToken ct)
    {
        int attempt = 0;

        while (!ct.IsCancellationRequested && !_disposed)
        {
            try
            {
                string? accessToken = await _auth.GetValidAccessTokenAsync(ct: ct);
                if (string.IsNullOrWhiteSpace(accessToken))
                {
                    if (_auth.CurrentSession == null)
                    {
                        _engine.SetSignedOut();
                        return;
                    }

                    // Transient refresh failure while offline; back off and retry
                    var retryDelay = ReconnectBackoff[Math.Min(attempt++, ReconnectBackoff.Length - 1)];
                    await Task.Delay(retryDelay, ct);
                    continue;
                }

                await RunSingleConnectionAsync(userId, accessToken, ct);
                attempt = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                App.Log($"[Realtime] Connection error: {ex.Message}");
            }

            if (ct.IsCancellationRequested || _disposed || _auth.CurrentSession == null)
            {
                return;
            }

            var delay = ReconnectBackoff[Math.Min(attempt++, ReconnectBackoff.Length - 1)];
            App.Log($"[Realtime] Reconnecting in {delay.TotalSeconds:0}s...");
            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task RunSingleConnectionAsync(string userId, string accessToken, CancellationToken ct)
    {
        string wsUrl = BuildRealtimeWebSocketUrl(_settings.SupabaseUrl, _settings.SupabaseAnonKey);

        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        await ws.ConnectAsync(new Uri(wsUrl), ct);

        _socket = ws;
        _activeTableId = null;
        _lastTableStateVersion = -1;
        _presenceUsersByKey.Clear();

        App.Log($"[Realtime] Connected WebSocket for user {userId}");

        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // 1. Join private user channel for membership + moderation events
        await JoinChannelAsync(ws, $"realtime:user:{userId}", accessToken, presenceEnabled: false, connCts.Token);

        // 2. Bootstrap current membership and active table state via PostgREST
        await BootstrapMembershipAndTableAsync(ws, userId, connCts.Token);

        // 3. Run heartbeat and receive loops concurrently
        var heartbeatTask = HeartbeatLoopAsync(ws, connCts.Token);
        var receiveTask = ReceiveLoopAsync(ws, userId, connCts.Token);

        await Task.WhenAny(heartbeatTask, receiveTask);
        connCts.Cancel();

        try { await Task.WhenAll(heartbeatTask, receiveTask); } catch { }

        if (_socket == ws)
        {
            _socket = null;
        }

        if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "closing", CancellationToken.None);
            }
            catch { }
        }
    }

    private async Task BootstrapMembershipAndTableAsync(ClientWebSocket ws, string userId, CancellationToken ct)
    {
        await _tableSwitchLock.WaitAsync(ct);
        try
        {
            var membership = await FetchCurrentMembershipAsync(userId, ct);
            if (membership == null || string.IsNullOrWhiteSpace(membership.TableId))
            {
                if (!string.IsNullOrWhiteSpace(_activeTableId))
                {
                    await LeaveChannelBestEffortAsync(ws, $"realtime:table:{_activeTableId}", ct);
                    _activeTableId = null;
                    _lastTableStateVersion = -1;
                    _presenceUsersByKey.Clear();
                }

                _engine.HandleNotSeated();
                return;
            }

            await SwitchToTableCoreAsync(ws, membership.TableId, ct);
        }
        finally
        {
            _tableSwitchLock.Release();
        }
    }

    private async Task SwitchToTableCoreAsync(ClientWebSocket ws, string tableId, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_activeTableId) &&
            !string.Equals(_activeTableId, tableId, StringComparison.OrdinalIgnoreCase))
        {
            await LeaveChannelBestEffortAsync(ws, $"realtime:table:{_activeTableId}", ct);
        }

        bool isNewTable = !string.Equals(_activeTableId, tableId, StringComparison.OrdinalIgnoreCase);
        _activeTableId = tableId;
        if (isNewTable)
        {
            _lastTableStateVersion = -1;
            _presenceUsersByKey.Clear();
        }

        string? token = await _auth.GetValidAccessTokenAsync(ct: ct);
        if (string.IsNullOrWhiteSpace(token)) return;

        var tableRow = await FetchTableRowAsync(tableId, ct);
        int memberCount = await FetchTableMemberCountAsync(tableId, ct);

        if (tableRow != null)
        {
            _lastTableStateVersion = tableRow.StateVersion;
            _engine.ApplyTableRow(tableRow, participantCount: memberCount);
            App.Log($"[Realtime] Synced table {tableRow.Code ?? tableRow.Id}: phase={tableRow.Phase}, v={tableRow.StateVersion}, members={memberCount}");
        }

        if (isNewTable)
        {
            await JoinChannelAsync(ws, $"realtime:table:{tableId}", token, presenceEnabled: true, ct);
        }
    }

    private async Task HeartbeatLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(HeartbeatInterval);
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (ws.State != WebSocketState.Open) break;

            await SendPhoenixMessageAsync(ws, "phoenix", "heartbeat", new { }, ct);
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, string userId, CancellationToken ct)
    {
        var buffer = new byte[8192];

        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    App.Log($"[Realtime] Server closed WebSocket ({result.CloseStatus}: {result.CloseStatusDescription})");
                    return;
                }
                if (result.Count > 0)
                {
                    ms.Write(buffer, 0, result.Count);
                }
            }
            while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Text) continue;

            string rawJson = Encoding.UTF8.GetString(ms.ToArray());
            await HandleIncomingFrameAsync(ws, userId, rawJson, ct);
        }
    }

    private async Task HandleIncomingFrameAsync(ClientWebSocket ws, string userId, string rawJson, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;

            string topic = root.TryGetProperty("topic", out var topicProp) ? topicProp.GetString() ?? "" : "";
            string ev = root.TryGetProperty("event", out var evProp) ? evProp.GetString() ?? "" : "";

            if (!root.TryGetProperty("payload", out var payload)) return;

            if (ev == "phx_reply")
            {
                if (payload.TryGetProperty("status", out var statusProp) &&
                    string.Equals(statusProp.GetString(), "error", StringComparison.OrdinalIgnoreCase))
                {
                    App.Log($"[Realtime] Channel error reply on '{topic}': {payload.GetRawText()}");
                }
                return;
            }

            if (ev == "broadcast")
            {
                string broadcastEvent = payload.TryGetProperty("event", out var bEv) ? bEv.GetString() ?? "" : "";
                if (!payload.TryGetProperty("payload", out var inner)) return;

                if (topic == $"realtime:user:{userId}")
                {
                    await HandleUserBroadcastAsync(ws, broadcastEvent, inner, ct);
                }
                else if (!string.IsNullOrWhiteSpace(_activeTableId) && topic == $"realtime:table:{_activeTableId}")
                {
                    HandleTableBroadcast(broadcastEvent, inner);
                }
                return;
            }

            if (!string.IsNullOrWhiteSpace(_activeTableId) && topic == $"realtime:table:{_activeTableId}")
            {
                if (ev == "presence_state")
                {
                    ApplyPresenceState(_presenceUsersByKey, payload);
                    int onlineCount = CountDistinctPresenceUsers(_presenceUsersByKey);
                    if (onlineCount > 0)
                    {
                        _engine.SetParticipantCount(onlineCount);
                    }
                }
                else if (ev == "presence_diff")
                {
                    ApplyPresenceDiff(_presenceUsersByKey, payload);
                    int onlineCount = CountDistinctPresenceUsers(_presenceUsersByKey);
                    if (onlineCount > 0)
                    {
                        _engine.SetParticipantCount(onlineCount);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            App.Log($"[Realtime] Failed to process frame: {ex.Message}");
        }
    }

    private async Task HandleUserBroadcastAsync(
        ClientWebSocket ws,
        string broadcastEvent,
        JsonElement innerPayload,
        CancellationToken ct)
    {
        if (broadcastEvent == "membership")
        {
            var msg = JsonSerializer.Deserialize<MembershipBroadcastPayload>(innerPayload.GetRawText(), JsonOptions);
            if (msg == null) return;

            App.Log($"[Realtime] Membership event: {msg.Event}, table_id={msg.TableId ?? "null"}");

            await _tableSwitchLock.WaitAsync(ct);
            try
            {
                if (msg.Event is "joined" or "moved" && !string.IsNullOrWhiteSpace(msg.TableId))
                {
                    await SwitchToTableCoreAsync(ws, msg.TableId, ct);
                }
                else if (msg.Event == "left")
                {
                    if (!string.IsNullOrWhiteSpace(_activeTableId))
                    {
                        await LeaveChannelBestEffortAsync(ws, $"realtime:table:{_activeTableId}", ct);
                        _activeTableId = null;
                        _lastTableStateVersion = -1;
                        _presenceUsersByKey.Clear();
                    }

                    long? leftAtMs = msg.ServerNow?.ToUnixTimeMilliseconds();
                    if (msg.ServerNow.HasValue)
                    {
                        _engine.RecordServerNow(msg.ServerNow.Value.ToUnixTimeMilliseconds());
                    }
                    _engine.HandleLeaveTable(leftAtMs);
                }
            }
            finally
            {
                _tableSwitchLock.Release();
            }
            return;
        }

        if (broadcastEvent == "moderation")
        {
            var mod = JsonSerializer.Deserialize<ModerationBroadcastPayload>(innerPayload.GetRawText(), JsonOptions);
            if (mod != null && string.Equals(mod.Event, "banned", StringComparison.OrdinalIgnoreCase))
            {
                App.Log("[Realtime] Account banned moderation broadcast received; signing out.");
                await _auth.SignOutAsync(notifyServer: false);
            }
        }
    }

    private void HandleTableBroadcast(string broadcastEvent, JsonElement innerPayload)
    {
        if (broadcastEvent != "state") return;

        var tableRow = JsonSerializer.Deserialize<SupabaseTableRow>(innerPayload.GetRawText(), JsonOptions);
        if (tableRow == null) return;

        if (!string.Equals(tableRow.Id, _activeTableId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (tableRow.StateVersion < _lastTableStateVersion)
        {
            return;
        }

        _lastTableStateVersion = tableRow.StateVersion;
        _engine.ApplyTableRow(tableRow);
        App.Log($"[Realtime] Table state update: phase={tableRow.Phase}, v={tableRow.StateVersion}, paused={tableRow.PausedAt.HasValue}");
    }

    private async Task PushAccessTokenToActiveChannelsAsync(string newAccessToken)
    {
        var ws = _socket;
        if (ws == null || ws.State != WebSocketState.Open) return;

        var userId = _connectedUserId;
        var tableId = _activeTableId;

        try
        {
            if (!string.IsNullOrWhiteSpace(userId))
            {
                await SendPhoenixMessageAsync(
                    ws,
                    $"realtime:user:{userId}",
                    "access_token",
                    new { access_token = newAccessToken },
                    CancellationToken.None);
            }

            if (!string.IsNullOrWhiteSpace(tableId))
            {
                await SendPhoenixMessageAsync(
                    ws,
                    $"realtime:table:{tableId}",
                    "access_token",
                    new { access_token = newAccessToken },
                    CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[Realtime] Failed to push refreshed access_token: {ex.Message}");
        }
    }

    private Task JoinChannelAsync(
        ClientWebSocket ws,
        string topic,
        string accessToken,
        bool presenceEnabled,
        CancellationToken ct)
    {
        var joinPayload = new
        {
            config = new
            {
                broadcast = new { self = false },
                presence = new { key = "", enabled = presenceEnabled },
                postgres_changes = Array.Empty<object>(),
                @private = true,
            },
            access_token = accessToken,
        };

        return SendPhoenixMessageAsync(ws, topic, "phx_join", joinPayload, ct);
    }

    private async Task LeaveChannelBestEffortAsync(ClientWebSocket ws, string topic, CancellationToken ct)
    {
        if (ws.State != WebSocketState.Open) return;
        try
        {
            await SendPhoenixMessageAsync(ws, topic, "phx_leave", new { }, ct);
        }
        catch { }
    }

    private async Task SendPhoenixMessageAsync(
        ClientWebSocket ws,
        string topic,
        string ev,
        object payload,
        CancellationToken ct)
    {
        string refId = Interlocked.Increment(ref _refCounter).ToString();
        string json = JsonSerializer.Serialize(new
        {
            topic,
            @event = ev,
            payload,
            @ref = refId,
        });

        byte[] bytes = Encoding.UTF8.GetBytes(json);

        await _sendLock.WaitAsync(ct);
        try
        {
            if (ws.State != WebSocketState.Open) return;
            await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task<SupabaseTableMemberRow?> FetchCurrentMembershipAsync(string userId, CancellationToken ct)
    {
        string url = $"{BaseRestUrl()}/table_members?select=user_id,table_id,status&user_id=eq.{Uri.EscapeDataString(userId)}&limit=1";
        string? json = await SendAuthenticatedGetAsync(url, ct);
        if (string.IsNullOrWhiteSpace(json)) return null;

        var rows = JsonSerializer.Deserialize<List<SupabaseTableMemberRow>>(json, JsonOptions);
        return rows?.FirstOrDefault();
    }

    private async Task<SupabaseTableRow?> FetchTableRowAsync(string tableId, CancellationToken ct)
    {
        string url =
            $"{BaseRestUrl()}/tables?select=id,code,phase,work_minutes,phase_started_at,phase_duration_sec,paused_at,paused_total_sec,state_version&id=eq.{Uri.EscapeDataString(tableId)}&limit=1";
        string? json = await SendAuthenticatedGetAsync(url, ct);
        if (string.IsNullOrWhiteSpace(json)) return null;

        var rows = JsonSerializer.Deserialize<List<SupabaseTableRow>>(json, JsonOptions);
        return rows?.FirstOrDefault();
    }

    private async Task<int> FetchTableMemberCountAsync(string tableId, CancellationToken ct)
    {
        string url = $"{BaseRestUrl()}/table_members?select=user_id&table_id=eq.{Uri.EscapeDataString(tableId)}";
        string? json = await SendAuthenticatedGetAsync(url, ct);
        if (string.IsNullOrWhiteSpace(json)) return 1;

        var rows = JsonSerializer.Deserialize<List<JsonElement>>(json, JsonOptions);
        return Math.Max(1, rows?.Count ?? 1);
    }

    private async Task<string?> SendAuthenticatedGetAsync(string url, CancellationToken ct)
    {
        string? token = await _auth.GetValidAccessTokenAsync(ct: ct);
        if (string.IsNullOrWhiteSpace(token)) return null;

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("apikey", _settings.SupabaseAnonKey.Trim());
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await _http.SendAsync(req, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            string? refreshedToken = await _auth.GetValidAccessTokenAsync(forceRefresh: true, ct: ct);
            if (string.IsNullOrWhiteSpace(refreshedToken)) return null;

            using var retry = new HttpRequestMessage(HttpMethod.Get, url);
            retry.Headers.Add("apikey", _settings.SupabaseAnonKey.Trim());
            retry.Headers.Authorization = new AuthenticationHeaderValue("Bearer", refreshedToken);
            retry.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var retryRes = await _http.SendAsync(retry, ct);
            if (!retryRes.IsSuccessStatusCode) return null;
            return await retryRes.Content.ReadAsStringAsync(ct);
        }

        if (!response.IsSuccessStatusCode)
        {
            App.Log($"[Realtime] REST GET {url} failed with {(int)response.StatusCode}");
            return null;
        }

        return await response.Content.ReadAsStringAsync(ct);
    }

    private string BaseRestUrl() => $"{_settings.SupabaseUrl.Trim().TrimEnd('/')}/rest/v1";

    public static string BuildRealtimeWebSocketUrl(string supabaseUrl, string anonKey)
    {
        string baseUrl = supabaseUrl.Trim().TrimEnd('/');
        string wsBase = baseUrl
            .Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase)
            .Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase);

        if (!wsBase.EndsWith("/realtime/v1", StringComparison.OrdinalIgnoreCase))
        {
            wsBase += "/realtime/v1";
        }

        return $"{wsBase}/websocket?apikey={Uri.EscapeDataString(anonKey.Trim())}&vsn=1.0.0";
    }

    public static void ApplyPresenceState(
        Dictionary<string, HashSet<string>> usersByKey,
        JsonElement presenceStatePayload)
    {
        usersByKey.Clear();
        if (presenceStatePayload.ValueKind != JsonValueKind.Object) return;

        foreach (var entry in presenceStatePayload.EnumerateObject())
        {
            var users = ExtractUserIdsFromPresenceEntry(entry.Value);
            if (users.Count > 0)
            {
                usersByKey[entry.Name] = users;
            }
        }
    }

    public static void ApplyPresenceDiff(
        Dictionary<string, HashSet<string>> usersByKey,
        JsonElement presenceDiffPayload)
    {
        if (presenceDiffPayload.ValueKind != JsonValueKind.Object) return;

        if (presenceDiffPayload.TryGetProperty("leaves", out var leaves) && leaves.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in leaves.EnumerateObject())
            {
                var leavingUsers = ExtractUserIdsFromPresenceEntry(entry.Value);
                if (usersByKey.TryGetValue(entry.Name, out var existing))
                {
                    if (leavingUsers.Count == 0)
                    {
                        usersByKey.Remove(entry.Name);
                    }
                    else
                    {
                        existing.ExceptWith(leavingUsers);
                        if (existing.Count == 0)
                        {
                            usersByKey.Remove(entry.Name);
                        }
                    }
                }
            }
        }

        if (presenceDiffPayload.TryGetProperty("joins", out var joins) && joins.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in joins.EnumerateObject())
            {
                var joiningUsers = ExtractUserIdsFromPresenceEntry(entry.Value);
                if (joiningUsers.Count == 0) continue;

                if (!usersByKey.TryGetValue(entry.Name, out var existing))
                {
                    existing = new HashSet<string>(StringComparer.Ordinal);
                    usersByKey[entry.Name] = existing;
                }
                existing.UnionWith(joiningUsers);
            }
        }
    }

    public static int CountDistinctPresenceUsers(Dictionary<string, HashSet<string>> usersByKey)
    {
        var distinct = new HashSet<string>(StringComparer.Ordinal);
        foreach (var set in usersByKey.Values)
        {
            distinct.UnionWith(set);
        }
        return distinct.Count;
    }

    private static HashSet<string> ExtractUserIdsFromPresenceEntry(JsonElement entryValue)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (entryValue.ValueKind != JsonValueKind.Object) return result;

        if (!entryValue.TryGetProperty("metas", out var metas) || metas.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var meta in metas.EnumerateArray())
        {
            if (meta.ValueKind != JsonValueKind.Object) continue;
            if (meta.TryGetProperty("userId", out var uid) && uid.ValueKind == JsonValueKind.String)
            {
                var value = uid.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    result.Add(value);
                }
            }
        }

        return result;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _auth.AuthStateChanged -= OnAuthStateChanged;
        _auth.SessionRefreshed -= OnSessionRefreshed;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;

        StopConnectionLoop();
        _sendLock.Dispose();
        _tableSwitchLock.Dispose();
    }
}

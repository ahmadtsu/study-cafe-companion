using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StudyCafe.Companion.Core;

public sealed class SupabaseAuthService : IDisposable
{
    private const string SessionFileName = "session.dat";
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(3);

    private readonly AppSettings _settings;
    private readonly HttpClient _http;
    private readonly string _sessionFilePath;
    private readonly Func<string, bool> _openUrl;
    private readonly SemaphoreSlim _authLock = new(1, 1);

    private SupabaseSession? _session;
    private bool _isSigningIn;
    private string? _activeAuthorizeUrl;
    private CancellationTokenSource? _signInCts;
    private System.Threading.Timer? _refreshTimer;
    private bool _disposed;

    public event Action<AuthStateSnapshot>? AuthStateChanged;
    public event Action<SupabaseSession>? SessionRefreshed;

    public SupabaseAuthService(
        AppSettings settings,
        HttpClient? httpClient = null,
        string? sessionFilePath = null,
        Func<string, bool>? openUrl = null)
    {
        _settings = settings;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _sessionFilePath = sessionFilePath ?? Path.Combine(AppSettings.AppDataDirectory, SessionFileName);
        _openUrl = openUrl ?? (url => BrowserLauncher.OpenUrl(url, preferNewWindow: true));
    }

    public SupabaseSession? CurrentSession => _session;
    public string? ActiveAuthorizeUrl => _activeAuthorizeUrl;

    public bool ReopenSignInBrowser()
    {
        var url = _activeAuthorizeUrl;
        if (string.IsNullOrWhiteSpace(url)) return false;
        App.Log("[Auth] Re-opening Google sign-in URL in browser...");
        return _openUrl(url);
    }

    public void CancelSignIn()
    {
        _signInCts?.Cancel();
    }

    public AuthStateSnapshot GetSnapshot(string? errorMessage = null)
    {
        var session = _session;
        return new AuthStateSnapshot(
            IsSignedIn: session != null && !string.IsNullOrWhiteSpace(session.AccessToken),
            IsSigningIn: _isSigningIn,
            UserId: session?.UserId,
            UserLabel: session?.UserLabel,
            ErrorMessage: errorMessage);
    }

    public async Task<bool> TryRestoreSessionAsync(CancellationToken ct = default)
    {
        await _authLock.WaitAsync(ct);
        try
        {
            var loaded = LoadSessionFromDisk();
            if (loaded == null || string.IsNullOrWhiteSpace(loaded.RefreshToken))
            {
                _session = null;
                NotifyAuthState();
                return false;
            }

            _session = loaded;

            if (_session.IsExpiringWithin(RefreshMargin))
            {
                var refreshed = await RefreshSessionCoreAsync(ct);
                if (!refreshed)
                {
                    NotifyAuthState();
                    return _session != null;
                }
            }

            ScheduleNextRefresh();
            NotifyAuthState();
            return _session != null;
        }
        finally
        {
            _authLock.Release();
        }
    }

    public async Task<bool> SignInWithGoogleAsync()
    {
        if (_disposed) return false;

        string baseUrl = _settings.SupabaseUrl.Trim().TrimEnd('/');
        string anonKey = _settings.SupabaseAnonKey.Trim();
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(anonKey))
        {
            App.Log("[Auth] Missing SupabaseUrl or SupabaseAnonKey in settings.");
            NotifyAuthState("Supabase configuration missing");
            return false;
        }

        // Cancel any previous in-flight sign-in attempt
        CancellationTokenSource localCts;
        await _authLock.WaitAsync();
        try
        {
            _signInCts?.Cancel();
            _signInCts?.Dispose();
            localCts = new CancellationTokenSource(SignInTimeout);
            _signInCts = localCts;
            _isSigningIn = true;
            NotifyAuthState();
        }
        finally
        {
            _authLock.Release();
        }

        TcpListener? listener = null;
        try
        {
            string codeVerifier = GenerateCodeVerifier();
            string codeChallenge = ComputeCodeChallenge(codeVerifier);
            int port = _settings.AuthCallbackPort > 0 ? _settings.AuthCallbackPort : AppSettings.DefaultAuthCallbackPort;
            string redirectUri = $"http://127.0.0.1:{port}/auth/callback";

            listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();

            string authorizeUrl = BuildGoogleAuthorizeUrl(baseUrl, redirectUri, codeChallenge);
            _activeAuthorizeUrl = authorizeUrl;
            NotifyAuthState();
            App.Log($"[Auth] Opening browser for Google sign-in (callback port {port})...");

            if (!_openUrl(authorizeUrl))
            {
                App.Log("[Auth] Browser launch returned false; user can retry or copy the sign-in link from the menu.");
            }

            var (authCode, callbackError) = await WaitForOAuthCallbackAsync(listener, localCts.Token);
            if (!string.IsNullOrWhiteSpace(callbackError))
            {
                App.Log($"[Auth] OAuth callback error: {callbackError}");
                await ClearSigningInFlagAsync(callbackError);
                return false;
            }

            if (string.IsNullOrWhiteSpace(authCode))
            {
                App.Log("[Auth] OAuth callback did not contain an authorization code.");
                await ClearSigningInFlagAsync("Sign-in cancelled");
                return false;
            }

            var session = await ExchangePkceCodeAsync(baseUrl, anonKey, authCode, codeVerifier, localCts.Token);
            if (session == null)
            {
                await ClearSigningInFlagAsync("Failed to complete sign-in");
                return false;
            }

            await _authLock.WaitAsync();
            try
            {
                _session = session;
                _isSigningIn = false;
                SaveSessionToDisk(session);
                ScheduleNextRefresh();
                NotifyAuthState();
            }
            finally
            {
                _authLock.Release();
            }

            App.Log($"[Auth] Signed in successfully as {session.UserLabel} ({session.UserId}).");
            return true;
        }
        catch (OperationCanceledException)
        {
            App.Log("[Auth] Sign-in timed out or was cancelled.");
            await ClearSigningInFlagAsync("Sign-in timed out");
            return false;
        }
        catch (SocketException ex)
        {
            App.Log($"[Auth] Could not listen on localhost callback port: {ex.Message}");
            await ClearSigningInFlagAsync("Callback port busy");
            return false;
        }
        catch (Exception ex)
        {
            App.Log($"[Auth] Sign-in error: {ex.Message}");
            await ClearSigningInFlagAsync("Sign-in failed");
            return false;
        }
        finally
        {
            _activeAuthorizeUrl = null;
            try { listener?.Stop(); } catch { }
        }
    }

    public async Task<string?> GetValidAccessTokenAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var current = _session;
        if (current == null) return null;

        if (!forceRefresh && !current.IsExpiringWithin(RefreshMargin))
        {
            return current.AccessToken;
        }

        await _authLock.WaitAsync(ct);
        try
        {
            if (_session == null) return null;
            if (!forceRefresh && !_session.IsExpiringWithin(RefreshMargin))
            {
                return _session.AccessToken;
            }

            bool ok = await RefreshSessionCoreAsync(ct);
            return ok ? _session?.AccessToken : null;
        }
        finally
        {
            _authLock.Release();
        }
    }

    public async Task SignOutAsync(bool notifyServer = true)
    {
        SupabaseSession? previous;
        await _authLock.WaitAsync();
        try
        {
            _signInCts?.Cancel();
            _isSigningIn = false;
            _refreshTimer?.Dispose();
            _refreshTimer = null;

            previous = _session;
            _session = null;
            DeleteSessionFromDisk();
            NotifyAuthState();
        }
        finally
        {
            _authLock.Release();
        }

        if (notifyServer && previous != null && !string.IsNullOrWhiteSpace(previous.AccessToken))
        {
            try
            {
                string baseUrl = _settings.SupabaseUrl.Trim().TrimEnd('/');
                string anonKey = _settings.SupabaseAnonKey.Trim();
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/auth/v1/logout?scope=local");
                req.Headers.Add("apikey", anonKey);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", previous.AccessToken);
                using var res = await _http.SendAsync(req);
                App.Log($"[Auth] Server logout status: {(int)res.StatusCode}");
            }
            catch (Exception ex)
            {
                App.Log($"[Auth] Best-effort server logout failed: {ex.Message}");
            }
        }
    }

    public static string GenerateCodeVerifier()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(32);
        return Base64UrlEncode(bytes);
    }

    public static string ComputeCodeChallenge(string codeVerifier)
    {
        byte[] hash = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        return Base64UrlEncode(hash);
    }

    public static string BuildGoogleAuthorizeUrl(string supabaseUrl, string redirectUri, string codeChallenge)
    {
        string baseUrl = supabaseUrl.Trim().TrimEnd('/');
        return $"{baseUrl}/auth/v1/authorize" +
               $"?provider=google" +
               $"&redirect_to={Uri.EscapeDataString(redirectUri)}" +
               $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
               $"&code_challenge_method=s256";
    }

    public static Dictionary<string, string> ParseQueryString(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query)) return result;

        string trimmed = query.StartsWith('?') ? query[1..] : query;
        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int idx = pair.IndexOf('=');
            if (idx < 0)
            {
                result[DecodeQueryComponent(pair)] = "";
            }
            else
            {
                string key = DecodeQueryComponent(pair[..idx]);
                string val = DecodeQueryComponent(pair[(idx + 1)..]);
                result[key] = val;
            }
        }
        return result;
    }

    public static SupabaseSession? ParseTokenResponse(string json, SupabaseSession? fallback = null)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("access_token", out var accessProp) ||
            accessProp.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(accessProp.GetString()))
        {
            return null;
        }

        string accessToken = accessProp.GetString()!;
        string refreshToken = root.TryGetProperty("refresh_token", out var refreshProp) && refreshProp.ValueKind == JsonValueKind.String
            ? refreshProp.GetString() ?? fallback?.RefreshToken ?? ""
            : fallback?.RefreshToken ?? "";

        long expiresAt;
        if (root.TryGetProperty("expires_at", out var expAtProp) && expAtProp.TryGetInt64(out long parsedExpAt))
        {
            expiresAt = parsedExpAt;
        }
        else if (root.TryGetProperty("expires_in", out var expInProp) && expInProp.TryGetInt64(out long parsedExpIn))
        {
            expiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + parsedExpIn;
        }
        else
        {
            expiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        }

        string userId = fallback?.UserId ?? "";
        string? email = fallback?.Email;
        string? displayName = fallback?.DisplayName;

        if (root.TryGetProperty("user", out var userProp) && userProp.ValueKind == JsonValueKind.Object)
        {
            if (userProp.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
            {
                userId = idProp.GetString() ?? userId;
            }
            if (userProp.TryGetProperty("email", out var emailProp) && emailProp.ValueKind == JsonValueKind.String)
            {
                email = emailProp.GetString();
            }
            if (userProp.TryGetProperty("user_metadata", out var metaProp) && metaProp.ValueKind == JsonValueKind.Object)
            {
                displayName = ExtractDisplayName(metaProp) ?? displayName;
            }
        }

        if (string.IsNullOrWhiteSpace(userId))
        {
            return null;
        }

        return new SupabaseSession
        {
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            ExpiresAtUnixSec = expiresAt,
            UserId = userId,
            Email = email,
            DisplayName = displayName,
        };
    }

    private static string? ExtractDisplayName(JsonElement meta)
    {
        foreach (string key in new[] { "display_name", "given_name", "full_name", "name" })
        {
            if (meta.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var value = prop.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }
        }
        return null;
    }

    private async Task<SupabaseSession?> ExchangePkceCodeAsync(
        string baseUrl,
        string anonKey,
        string authCode,
        string codeVerifier,
        CancellationToken ct)
    {
        var bodyJson = JsonSerializer.Serialize(new
        {
            auth_code = authCode,
            code_verifier = codeVerifier,
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/auth/v1/token?grant_type=pkce")
        {
            Content = new StringContent(bodyJson, Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("apikey", anonKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var res = await _http.SendAsync(req, ct);
        string responseText = await res.Content.ReadAsStringAsync(ct);

        if (!res.IsSuccessStatusCode)
        {
            App.Log($"[Auth] PKCE token exchange failed ({(int)res.StatusCode}): {responseText}");
            return null;
        }

        return ParseTokenResponse(responseText);
    }

    private async Task<bool> RefreshSessionCoreAsync(CancellationToken ct)
    {
        if (_session == null || string.IsNullOrWhiteSpace(_session.RefreshToken))
        {
            return false;
        }

        string baseUrl = _settings.SupabaseUrl.Trim().TrimEnd('/');
        string anonKey = _settings.SupabaseAnonKey.Trim();
        var bodyJson = JsonSerializer.Serialize(new { refresh_token = _session.RefreshToken });

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/auth/v1/token?grant_type=refresh_token")
            {
                Content = new StringContent(bodyJson, Encoding.UTF8, "application/json"),
            };
            req.Headers.Add("apikey", anonKey);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var res = await _http.SendAsync(req, ct);
            string responseText = await res.Content.ReadAsStringAsync(ct);

            if (res.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
            {
                App.Log($"[Auth] Refresh token rejected ({(int)res.StatusCode}); clearing saved session.");
                _session = null;
                _refreshTimer?.Dispose();
                _refreshTimer = null;
                DeleteSessionFromDisk();
                NotifyAuthState();
                return false;
            }

            if (!res.IsSuccessStatusCode)
            {
                App.Log($"[Auth] Refresh failed with transient status {(int)res.StatusCode}; keeping session for retry.");
                return false;
            }

            var updated = ParseTokenResponse(responseText, _session);
            if (updated == null)
            {
                App.Log("[Auth] Failed to parse refreshed session response.");
                return false;
            }

            _session = updated;
            SaveSessionToDisk(updated);
            ScheduleNextRefresh();
            App.Log("[Auth] Access token refreshed.");
            SessionRefreshed?.Invoke(updated);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            App.Log($"[Auth] Transient refresh error: {ex.Message}");
            return false;
        }
    }

    private void ScheduleNextRefresh()
    {
        _refreshTimer?.Dispose();
        _refreshTimer = null;

        if (_disposed || _session == null) return;

        long nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long delaySec = Math.Max(30, _session.ExpiresAtUnixSec - nowSec - (long)RefreshMargin.TotalSeconds);
        TimeSpan delay = TimeSpan.FromSeconds(Math.Min(delaySec, 3600));

        _refreshTimer = new System.Threading.Timer(_ =>
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await GetValidAccessTokenAsync(forceRefresh: true);
                }
                catch (Exception ex)
                {
                    App.Log($"[Auth] Scheduled refresh error: {ex.Message}");
                }
            });
        }, null, delay, Timeout.InfiniteTimeSpan);
    }

    private async Task ClearSigningInFlagAsync(string? errorMessage)
    {
        if (_disposed) return;

        try
        {
            await _authLock.WaitAsync();
            try
            {
                if (_disposed) return;
                _isSigningIn = false;
                NotifyAuthState(errorMessage);
            }
            finally
            {
                _authLock.Release();
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void NotifyAuthState(string? errorMessage = null)
    {
        AuthStateChanged?.Invoke(GetSnapshot(errorMessage));
    }

    private static async Task<(string? Code, string? Error)> WaitForOAuthCallbackAsync(
        TcpListener listener,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            client.ReceiveTimeout = 5000;
            client.SendTimeout = 5000;

            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);

            var requestLine = await reader.ReadLineAsync(ct);
            if (string.IsNullOrWhiteSpace(requestLine)) continue;

            // Drain headers
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync(ct))) { }

            var parts = requestLine.Split(' ', 3);
            if (parts.Length < 2) continue;

            string rawTarget = parts[1];
            int qIdx = rawTarget.IndexOf('?');
            string path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
            string query = qIdx >= 0 ? rawTarget[(qIdx + 1)..] : "";

            if (!path.Equals("/auth/callback", StringComparison.OrdinalIgnoreCase))
            {
                await SendHtmlAsync(stream, 404, "Not Found", "<!doctype html><html><body>Not found</body></html>", ct);
                continue;
            }

            var queryParams = ParseQueryString(query);
            queryParams.TryGetValue("code", out var code);
            queryParams.TryGetValue("error", out var error);
            queryParams.TryGetValue("error_description", out var errorDesc);

            if (!string.IsNullOrWhiteSpace(error))
            {
                string message = !string.IsNullOrWhiteSpace(errorDesc) ? errorDesc : error;
                await SendHtmlAsync(
                    stream,
                    200,
                    "OK",
                    BuildCallbackHtml(false, $"Sign-in could not be completed ({WebUtility.HtmlEncode(message)})."),
                    ct);
                return (null, message);
            }

            if (!string.IsNullOrWhiteSpace(code))
            {
                await SendHtmlAsync(
                    stream,
                    200,
                    "OK",
                    BuildCallbackHtml(true, "You're signed in to Study Cafe Companion. You can close this tab."),
                    ct);
                return (code, null);
            }

            await SendHtmlAsync(
                stream,
                400,
                "Bad Request",
                BuildCallbackHtml(false, "Missing authorization code. Please try signing in again."),
                ct);
            return (null, "Missing authorization code");
        }

        return (null, "Cancelled");
    }

    private static string BuildCallbackHtml(bool success, string message)
    {
        string accent = success ? "#5EAA8D" : "#EF4444";
        string title = success ? "Connected to Study Cafe" : "Sign-in Failed";
        return $$"""
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8" />
          <title>{{title}}</title>
          <style>
            body {
              margin: 0; min-height: 100vh; display: grid; place-items: center;
              font-family: "Segoe UI Variable", "Segoe UI", system-ui, sans-serif;
              background: #171615; color: #f4f1ea;
            }
            .card {
              max-width: 420px; padding: 32px 36px; border-radius: 14px;
              background: #22201e; border: 1px solid #35312e; text-align: center;
            }
            .dot {
              width: 12px; height: 12px; border-radius: 50%;
              background: {{accent}}; display: inline-block; margin-bottom: 14px;
            }
            h1 { margin: 0 0 10px; font-size: 20px; font-weight: 600; }
            p { margin: 0; font-size: 14px; line-height: 1.5; color: #c7c0b5; }
          </style>
        </head>
        <body>
          <div class="card">
            <div class="dot"></div>
            <h1>{{title}}</h1>
            <p>{{message}}</p>
          </div>
        </body>
        </html>
        """;
    }

    private static async Task SendHtmlAsync(
        NetworkStream stream,
        int statusCode,
        string statusText,
        string html,
        CancellationToken ct)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(html);
        var header =
            $"HTTP/1.1 {statusCode} {statusText}\r\n" +
            "Content-Type: text/html; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Connection: close\r\n\r\n";
        var headerBytes = Encoding.UTF8.GetBytes(header);
        await stream.WriteAsync(headerBytes, ct);
        await stream.WriteAsync(bodyBytes, ct);
        await stream.FlushAsync(ct);
    }

    private void SaveSessionToDisk(SupabaseSession session)
    {
        try
        {
            var dir = Path.GetDirectoryName(_sessionFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            byte[] plainBytes = JsonSerializer.SerializeToUtf8Bytes(session);
            byte[] protectedBytes = DpapiHelper.Protect(plainBytes);
            File.WriteAllBytes(_sessionFilePath, protectedBytes);
        }
        catch (Exception ex)
        {
            App.Log($"[Auth] Failed to persist session: {ex.Message}");
        }
    }

    private SupabaseSession? LoadSessionFromDisk()
    {
        try
        {
            if (!File.Exists(_sessionFilePath)) return null;
            byte[] protectedBytes = File.ReadAllBytes(_sessionFilePath);
            byte[] plainBytes = DpapiHelper.Unprotect(protectedBytes);
            return JsonSerializer.Deserialize<SupabaseSession>(plainBytes);
        }
        catch (Exception ex)
        {
            App.Log($"[Auth] Failed to load saved session: {ex.Message}");
            return null;
        }
    }

    private void DeleteSessionFromDisk()
    {
        try
        {
            if (File.Exists(_sessionFilePath))
            {
                File.Delete(_sessionFilePath);
            }
        }
        catch (Exception ex)
        {
            App.Log($"[Auth] Failed to delete session file: {ex.Message}");
        }
    }

    private static string Base64UrlEncode(byte[] bytes)
    {
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static string DecodeQueryComponent(string value)
    {
        return Uri.UnescapeDataString(value.Replace('+', ' '));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _signInCts?.Cancel(); } catch { }
        _signInCts?.Dispose();
        _refreshTimer?.Dispose();
        _authLock.Dispose();
    }

    private static class DpapiHelper
    {
        private const int CryptProtectUiForbidden = 0x01;

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int cbData;
            public nint pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptProtectData(
            ref DataBlob pDataIn,
            string? szDataDescr,
            nint pOptionalEntropy,
            nint pvReserved,
            nint pPromptStruct,
            int dwFlags,
            out DataBlob pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CryptUnprotectData(
            ref DataBlob pDataIn,
            nint ppszDataDescr,
            nint pOptionalEntropy,
            nint pvReserved,
            nint pPromptStruct,
            int dwFlags,
            out DataBlob pDataOut);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint LocalFree(nint hMem);

        public static byte[] Protect(byte[] plainBytes)
        {
            var inputHandle = GCHandle.Alloc(plainBytes, GCHandleType.Pinned);
            try
            {
                var inputBlob = new DataBlob
                {
                    cbData = plainBytes.Length,
                    pbData = inputHandle.AddrOfPinnedObject(),
                };

                if (!CryptProtectData(ref inputBlob, "StudyCafeCompanionSession", nint.Zero, nint.Zero, nint.Zero, CryptProtectUiForbidden, out var outputBlob))
                {
                    throw new IOException($"CryptProtectData failed with error {Marshal.GetLastWin32Error()}");
                }

                try
                {
                    byte[] result = new byte[outputBlob.cbData];
                    Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
                    return result;
                }
                finally
                {
                    if (outputBlob.pbData != nint.Zero) LocalFree(outputBlob.pbData);
                }
            }
            finally
            {
                inputHandle.Free();
            }
        }

        public static byte[] Unprotect(byte[] encryptedBytes)
        {
            var inputHandle = GCHandle.Alloc(encryptedBytes, GCHandleType.Pinned);
            try
            {
                var inputBlob = new DataBlob
                {
                    cbData = encryptedBytes.Length,
                    pbData = inputHandle.AddrOfPinnedObject(),
                };

                if (!CryptUnprotectData(ref inputBlob, nint.Zero, nint.Zero, nint.Zero, nint.Zero, CryptProtectUiForbidden, out var outputBlob))
                {
                    throw new IOException($"CryptUnprotectData failed with error {Marshal.GetLastWin32Error()}");
                }

                try
                {
                    byte[] result = new byte[outputBlob.cbData];
                    Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
                    return result;
                }
                finally
                {
                    if (outputBlob.pbData != nint.Zero) LocalFree(outputBlob.pbData);
                }
            }
            finally
            {
                inputHandle.Free();
            }
        }
    }
}

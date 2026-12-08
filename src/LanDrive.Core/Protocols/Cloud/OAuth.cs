using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LanDrive.Core.Remote;

namespace LanDrive.Core.Protocols.Cloud;

/// <summary>OAuth 2.0 endpoints of a cloud (authorization code flow with PKCE, public client without a secret).</summary>
public sealed record OAuthProvider(string Name, string AuthorizeUrl, string TokenUrl, string? Scope, IReadOnlyDictionary<string, string> ExtraAuthorizeParameters)
{
    /// <summary>Fixed loopback port of the redirect URI http://localhost:53681/ (registered in the app consoles).</summary>
    public const int RedirectPort = 53681;

    public static string RedirectUri(int port) => $"http://localhost:{port}/";

    public static OAuthProvider Dropbox { get; } = new("Dropbox",
        "https://www.dropbox.com/oauth2/authorize", "https://api.dropboxapi.com/oauth2/token", null,
        new Dictionary<string, string> { ["token_access_type"] = "offline" });

    /// <summary>Microsoft accounts and work/school accounts; Files.ReadWrite covers the user's own OneDrive.</summary>
    public static OAuthProvider OneDrive { get; } = new("OneDrive",
        "https://login.microsoftonline.com/common/oauth2/v2.0/authorize", "https://login.microsoftonline.com/common/oauth2/v2.0/token",
        "Files.ReadWrite offline_access User.Read",
        new Dictionary<string, string> { ["prompt"] = "select_account" });
}

/// <summary>Tokens returned by the token endpoint.</summary>
public sealed record OAuthTokens(string AccessToken, string? RefreshToken, DateTime ExpiresUtc);

public static class OAuthLogin
{
    /// <summary>PKCE verifier (43–128 characters of base64url).</summary>
    public static string CreateVerifier() => Base64Url(RandomNumberGenerator.GetBytes(48));

    public static string Challenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    internal static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static Uri BuildAuthorizeUri(OAuthProvider provider, string clientId, string redirectUri, string challenge, string state)
    {
        var query = new List<KeyValuePair<string, string>>
        {
            new("client_id", clientId),
            new("response_type", "code"),
            new("redirect_uri", redirectUri),
            new("code_challenge", challenge),
            new("code_challenge_method", "S256"),
            new("state", state),
        };
        if (provider.Scope is not null) query.Add(new("scope", provider.Scope));
        query.AddRange(provider.ExtraAuthorizeParameters);
        return new Uri(provider.AuthorizeUrl + "?" + string.Join("&", query.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}")));
    }

    /// <summary>
    /// Signs in through the system browser: <paramref name="openBrowser"/> opens the authorization page, the answer comes
    /// to a one-shot HTTP listener on the loopback interface, the code is exchanged for tokens.
    /// </summary>
    public static async Task<OAuthTokens> LoginAsync(OAuthProvider provider, string clientId, HttpClient http, Action<Uri> openBrowser,
        CancellationToken cancellationToken, int port = OAuthProvider.RedirectPort, string? successHtml = null)
    {
        string verifier = CreateVerifier();
        string state = Base64Url(RandomNumberGenerator.GetBytes(16));
        string redirect = OAuthProvider.RedirectUri(port);
        using var receiver = new LoopbackReceiver(port);
        openBrowser(BuildAuthorizeUri(provider, clientId, redirect, Challenge(verifier), state));
        var query = await receiver.WaitAsync(successHtml, cancellationToken).ConfigureAwait(false);
        if (query.TryGetValue("error", out var error))
        {
            query.TryGetValue("error_description", out var description);
            throw new RemoteException(RemoteError.AuthenticationFailed, $"{provider.Name}: {description ?? error}");
        }
        if (!query.TryGetValue("state", out var gotState) || gotState != state)
            throw new RemoteException(RemoteError.AuthenticationFailed, "The sign-in answer does not belong to this request.");
        if (!query.TryGetValue("code", out var code))
            throw new RemoteException(RemoteError.AuthenticationFailed, "The sign-in answer has no code.");

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = clientId,
            ["redirect_uri"] = redirect,
            ["code_verifier"] = verifier,
        };
        if (provider.Scope is not null) form["scope"] = provider.Scope;
        return await RequestTokensAsync(http, provider.TokenUrl, form, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>POSTs a token request; maps "invalid_grant" and similar to <see cref="RemoteError.AuthenticationFailed"/>.</summary>
    public static async Task<OAuthTokens> RequestTokensAsync(HttpClient http, string tokenUrl, IDictionary<string, string> form, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.PostAsync(tokenUrl, new FormUrlEncodedContent(form), ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new RemoteException(RemoteError.ConnectionLost, ex.Message, ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new RemoteException(RemoteError.Timeout, "The sign-in server did not answer in time.", ex);
        }
        using (response)
        {
            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            JsonElement root;
            try { root = JsonDocument.Parse(body).RootElement; }
            catch (JsonException) { root = default; }
            if (!response.IsSuccessStatusCode)
            {
                string error = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var e) ? e.ToString() : ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture);
                string? description = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error_description", out var d) ? d.GetString() : null;
                var kind = (int)response.StatusCode is 400 or 401 ? RemoteError.AuthenticationFailed
                    : (int)response.StatusCode >= 500 ? RemoteError.ConnectionLost : RemoteError.Other;
                throw new RemoteException(kind, $"Sign-in failed: {description ?? error}. Sign in again in the connection settings.");
            }
            string access = root.GetProperty("access_token").GetString() ?? throw new RemoteException(RemoteError.AuthenticationFailed, "No access token.");
            string? refresh = root.TryGetProperty("refresh_token", out var r) ? r.GetString() : null;
            int expires = root.TryGetProperty("expires_in", out var x) && x.TryGetInt32(out int s) ? s : 3600;
            return new OAuthTokens(access, refresh, DateTime.UtcNow.AddSeconds(expires));
        }
    }

    /// <summary>Waits for one "GET /?code=…" on localhost (IPv4 and IPv6) and answers with a small page.</summary>
    private sealed class LoopbackReceiver : IDisposable
    {
        private readonly List<TcpListener> _listeners = [];

        public LoopbackReceiver(int port)
        {
            foreach (var address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
            {
                try
                {
                    var l = new TcpListener(address, port);
                    l.Start();
                    _listeners.Add(l);
                }
                catch (SocketException) when (address.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    // No IPv6: localhost resolves to 127.0.0.1 then.
                }
                catch (SocketException ex)
                {
                    throw new RemoteException(RemoteError.Other, $"Port {port} for the sign-in answer is busy (another program?): {ex.Message}", ex);
                }
            }
        }

        public async Task<Dictionary<string, string>> WaitAsync(string? successHtml, CancellationToken ct)
        {
            using var reg = ct.Register(Dispose);
            var accepts = _listeners.ToDictionary(l => l, l => l.AcceptTcpClientAsync(ct).AsTask());
            while (true)
            {
                Task<TcpClient> done;
                try { done = await Task.WhenAny(accepts.Values).ConfigureAwait(false); }
                catch (ObjectDisposedException) { ct.ThrowIfCancellationRequested(); throw; }
                TcpClient client;
                try { client = await done.ConfigureAwait(false); }
                catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
                var listener = accepts.First(p => p.Value == done).Key;
                accepts[listener] = listener.AcceptTcpClientAsync(ct).AsTask();
                using (client)
                {
                    var stream = client.GetStream();
                    string? requestLine = await ReadLineAsync(stream, ct).ConfigureAwait(false);
                    var parts = requestLine?.Split(' ');
                    string target = parts is { Length: >= 2 } ? parts[1] : "";
                    int q = target.IndexOf('?');
                    string path = q < 0 ? target : target[..q];
                    if (path != "/" || q < 0)
                    {
                        await WriteAsync(stream, "404 Not Found", "", ct).ConfigureAwait(false); // favicon and the like
                        continue;
                    }
                    var query = ParseQuery(target[(q + 1)..]);
                    await WriteAsync(stream, "200 OK", successHtml ?? DefaultPage(query.ContainsKey("error")), ct).ConfigureAwait(false);
                    return query;
                }
            }
        }

        private static string DefaultPage(bool error) =>
            "<!doctype html><meta charset=utf-8><title>LanDrive</title><body style=\"font-family:Segoe UI,sans-serif;padding:40px\">" +
            (error ? "<h2>LanDrive: sign-in was not completed</h2>" : "<h2>LanDrive: signed in</h2><p>You can close this tab and return to LanDrive.</p>") + "</body>";

        private static async Task<string?> ReadLineAsync(NetworkStream stream, CancellationToken ct)
        {
            var buffer = new byte[8192];
            int total = 0;
            while (total < buffer.Length)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
                if (n == 0) break;
                total += n;
                int end = Array.IndexOf(buffer, (byte)'\n', 0, total);
                if (end >= 0) return Encoding.ASCII.GetString(buffer, 0, end).TrimEnd('\r');
            }
            return total == 0 ? null : Encoding.ASCII.GetString(buffer, 0, total);
        }

        private static async Task WriteAsync(NetworkStream stream, string status, string html, CancellationToken ct)
        {
            byte[] body = Encoding.UTF8.GetBytes(html);
            byte[] head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(head, ct).ConfigureAwait(false);
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }

        public void Dispose()
        {
            foreach (var l in _listeners)
            {
                try { l.Stop(); } catch (SocketException) { }
            }
        }
    }

    internal static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            string key = Uri.UnescapeDataString((eq < 0 ? pair : pair[..eq]).Replace('+', ' '));
            string value = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            result[key] = value;
        }
        return result;
    }
}

/// <summary>
/// Keeps an access token fresh with the refresh token. Providers that rotate refresh tokens (Microsoft) return a new one
/// with every refresh: <see cref="RefreshTokenChanged"/> lets the caller store it.
/// </summary>
public sealed class OAuthSession(OAuthProvider provider, string clientId, string refreshToken, HttpClient http) : IDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private OAuthTokens? _tokens;

    public string RefreshToken { get; private set; } = refreshToken;

    public event EventHandler<string>? RefreshTokenChanged;

    public async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        if (_tokens is { } t && t.ExpiresUtc > DateTime.UtcNow.AddMinutes(2)) return t.AccessToken;
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_tokens is { } t2 && t2.ExpiresUtc > DateTime.UtcNow.AddMinutes(2)) return t2.AccessToken;
            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = RefreshToken,
                ["client_id"] = clientId,
            };
            if (provider.Scope is not null) form["scope"] = provider.Scope;
            var tokens = await OAuthLogin.RequestTokensAsync(http, provider.TokenUrl, form, ct).ConfigureAwait(false);
            _tokens = tokens;
            if (!string.IsNullOrEmpty(tokens.RefreshToken) && tokens.RefreshToken != RefreshToken)
            {
                RefreshToken = tokens.RefreshToken;
                RefreshTokenChanged?.Invoke(this, tokens.RefreshToken);
            }
            return tokens.AccessToken;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>The server rejected the access token (401): get a new one next time.</summary>
    public void Invalidate(string accessToken)
    {
        if (_tokens?.AccessToken == accessToken) _tokens = null;
    }

    public void Dispose() => _lock.Dispose();
}

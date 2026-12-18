using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Balsoft.Hive.BDC.Hosting;

/// <summary>
/// Settings section HiveBDC:P2Plus:SignIn: the Hive BDC Entra app registration the editor signs in with. A public client
/// (no secret): its redirect URI is http://localhost and http://127.0.0.1 under "Mobile and desktop applications".
/// Empty: no sign-in, the editor uses the Windows user.
/// </summary>
public sealed class SignInOptions
{
    public string TenantId { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string Instance { get; set; } = "https://login.microsoftonline.com";

    public bool Enabled => TenantId.Trim().Length > 0 && ClientId.Trim().Length > 0;
}

/// <summary>A signed-in editor user: name for the screen, user for the records, the app roles of the token.</summary>
/// <summary>A signed-in user. <see cref="Key"/> names the person for their own settings: tenant and object id when the token has them.</summary>
public sealed record EditorSession(string Id, string User, string Name, IReadOnlyList<string> Roles, DateTimeOffset Expires, string Key = "");

/// <summary>
/// Entra sign-in for the editor on this machine: OpenID Connect authorization code flow with PKCE. The id_token comes
/// from the token endpoint over TLS, which OpenID Connect Core 3.1.3.7 accepts in place of its signature; issuer,
/// audience, tenant, expiry and nonce are checked. Sessions live in memory for 8 hours and end with the editor.
/// </summary>
public sealed class EditorSignIn(SignInOptions options, HttpClient http, TimeProvider? clock = null)
{
    public const string Cookie = "hivebdc_editor";

    /// <summary>Holds the state of a sign-in this browser started, so an answer only counts in that browser (login CSRF).</summary>
    public const string StateCookie = "hivebdc_signin";
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(8);
    private static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, (string Verifier, string Nonce, string ReturnTo, DateTimeOffset At, string Scopes)> _pending = new();
    private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset Expires)> _graphTokens = new();

    /// <summary>What the Users and roles page asks Microsoft Graph for, consented when an Administrator first opens it. Read only: roles are changed in Entra.</summary>
    public const string GraphScopes = "https://graph.microsoft.com/User.ReadBasic.All https://graph.microsoft.com/Application.Read.All https://graph.microsoft.com/GroupMember.ReadBasic.All";
    private readonly ConcurrentDictionary<string, EditorSession> _sessions = new();

    public bool Enabled => options.Enabled;

    private string Authority => $"{options.Instance.TrimEnd('/')}/{options.TenantId.Trim()}";

    /// <summary>The Entra page that signs the user in and comes back to <paramref name="redirectUri"/>.</summary>
    public string Start(string redirectUri, string returnTo) => Start(redirectUri, returnTo, out _);

    public string Start(string redirectUri, string returnTo, out string startedState) => Start(redirectUri, returnTo, "", out startedState);

    /// <summary>A sign-in that also asks for <paramref name="extraScopes"/>: the access token stays in memory with the session.</summary>
    public string Start(string redirectUri, string returnTo, string extraScopes, out string startedState)
    {
        var now = _clock.GetUtcNow();
        foreach (var old in _pending.Where(p => now - p.Value.At > PendingLifetime)) _pending.TryRemove(old.Key, out _);
        string state = Random(24), nonce = Random(24), verifier = Random(48);
        _pending[state] = (verifier, nonce, SafeReturn(returnTo), now, extraScopes.Trim());
        startedState = state;
        string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return $"{Authority}/oauth2/v2.0/authorize?client_id={Uri.EscapeDataString(options.ClientId.Trim())}&response_type=code"
            + $"&redirect_uri={Uri.EscapeDataString(redirectUri)}&response_mode=query&scope={Uri.EscapeDataString(Scopes(extraScopes))}"
            + $"&state={state}&nonce={nonce}&code_challenge={challenge}&code_challenge_method=S256";
    }

    /// <summary>The answer from Entra: a session, or why there is none, and where the user was going.</summary>
    public async Task<(EditorSession? Session, string? Problem, string ReturnTo)> Complete(string? state, string? code, string? error,
        string? errorDescription, string redirectUri, CancellationToken ct)
    {
        if (state is null || !_pending.TryRemove(state, out var pending) || _clock.GetUtcNow() - pending.At > PendingLifetime)
            return (null, "The sign-in answer does not belong to a sign-in this editor started. Sign in again.", "/");
        if (error is not null)
            return (null, $"Entra refused the sign-in: {error}{(errorDescription is null ? "" : " (" + errorDescription + ")")}", pending.ReturnTo);
        if (string.IsNullOrEmpty(code)) return (null, "The sign-in answer has no code.", pending.ReturnTo);

        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = options.ClientId.Trim(),
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = pending.Verifier,
            ["scope"] = Scopes(pending.Scopes),
        });
        string body;
        try
        {
            using var response = await http.PostAsync($"{Authority}/oauth2/v2.0/token", form, ct);
            body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                return (null, $"Entra did not hand out a token ({(int)response.StatusCode}): {ErrorOf(body)}", pending.ReturnTo);
        }
        catch (HttpRequestException ex)
        {
            return (null, $"Entra is not reachable: {ex.Message}", pending.ReturnTo);
        }
        string? idToken;
        try
        {
            using var doc = JsonDocument.Parse(body);
            idToken = doc.RootElement.TryGetProperty("id_token", out var t) ? t.GetString() : null;
        }
        catch (JsonException)
        {
            idToken = null;
        }
        if (idToken is null) return (null, "Entra's answer has no id_token.", pending.ReturnTo);
        var (session, problem) = Check(idToken, pending.Nonce);
        if (session is null) return (null, problem, pending.ReturnTo);
        _sessions[session.Id] = session;
        if (pending.Scopes.Length > 0 && AccessToken(body) is { } access) _graphTokens[session.Id] = access;
        return (session, null, pending.ReturnTo);
    }

    /// <summary>The claims of the id_token checked against this app, tenant, time and the sign-in's nonce.</summary>
    internal (EditorSession? Session, string? Problem) Check(string idToken, string nonce)
    {
        string[] parts = idToken.Split('.');
        if (parts.Length != 3) return (null, "The id_token is not a JWT.");
        JsonElement claims;
        try
        {
            using var doc = JsonDocument.Parse(FromBase64Url(parts[1]));
            claims = doc.RootElement.Clone();
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return (null, "The id_token cannot be read.");
        }
        string Claim(string name) => claims.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        string tenant = options.TenantId.Trim();
        if (!string.Equals(Claim("iss"), $"{options.Instance.TrimEnd('/')}/{tenant}/v2.0", StringComparison.OrdinalIgnoreCase))
            return (null, "The id_token comes from another issuer.");
        if (!string.Equals(Claim("aud"), options.ClientId.Trim(), StringComparison.OrdinalIgnoreCase))
            return (null, "The id_token is meant for another app.");
        if (!string.Equals(Claim("tid"), tenant, StringComparison.OrdinalIgnoreCase))
            return (null, "The id_token is from another tenant.");
        if (!string.Equals(Claim("nonce"), nonce, StringComparison.Ordinal))
            return (null, "The id_token does not belong to this sign-in.");
        var now = _clock.GetUtcNow();
        if (!claims.TryGetProperty("exp", out var exp) || exp.ValueKind != JsonValueKind.Number
            || DateTimeOffset.FromUnixTimeSeconds(exp.GetInt64()) < now - Skew)
            return (null, "The id_token has expired.");
        var roles = claims.TryGetProperty("roles", out var r) && r.ValueKind == JsonValueKind.Array
            ? r.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : [];
        string user = Claim("preferred_username") is { Length: > 0 } pu ? pu : Claim("upn") is { Length: > 0 } upn ? upn : Claim("oid");
        string name = Claim("name") is { Length: > 0 } n ? n : user;
        string key = Claim("oid") is { Length: > 0 } oid ? P2Plus.CompanyAccess.EntraKey(Claim("tid"), oid) : "entra:" + user.ToLowerInvariant();
        return (new EditorSession(Random(32), user, name, roles, now + Lifetime, key), null);
    }

    public EditorSession? Find(string? id)
    {
        if (string.IsNullOrEmpty(id) || !_sessions.TryGetValue(id, out var session)) return null;
        if (session.Expires > _clock.GetUtcNow()) return session;
        _sessions.TryRemove(id, out _);
        return null;
    }

    public string ClientId => options.ClientId.Trim();

    public string TenantId => options.TenantId.Trim();

    /// <summary>Keeps a session made elsewhere (tests), with a Graph token when given.</summary>
    internal void Remember(EditorSession session, string? graphToken = null)
    {
        _sessions[session.Id] = session;
        if (graphToken is not null) _graphTokens[session.Id] = (graphToken, _clock.GetUtcNow() + TimeSpan.FromHours(1));
    }

    /// <summary>The Microsoft Graph token of this session, while it is valid; null when it was never consented.</summary>
    public string? GraphToken(string? sessionId)
        => sessionId is not null && _graphTokens.TryGetValue(sessionId, out var t) && t.Expires > _clock.GetUtcNow() + TimeSpan.FromMinutes(1) ? t.Token : null;

    private static string Scopes(string extra) => extra.Length == 0 ? "openid profile" : "openid profile " + extra;

    private (string, DateTimeOffset)? AccessToken(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (!root.TryGetProperty("access_token", out var token) || token.GetString() is not { Length: > 0 } value) return null;
            int seconds = root.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out int s) ? s : 3600;
            return (value, _clock.GetUtcNow() + TimeSpan.FromSeconds(seconds));
        }
        catch (JsonException) { return null; }
    }

    public void End(string? id)
    {
        if (id is not null) _graphTokens.TryRemove(id, out _);
        if (!string.IsNullOrEmpty(id)) _sessions.TryRemove(id, out _);
    }

    /// <summary>Only a path of this editor: never another site (open redirect).</summary>
    internal static string SafeReturn(string? path)
        => path is { Length: > 0 } p && p[0] == '/' && !p.StartsWith("//", StringComparison.Ordinal) && !p.Contains('\\') && !p.Contains("://")
            && !p.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch)) ? p : "/";

    private static string ErrorOf(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("error_description", out var d) ? d.GetString() ?? "" : body.Length > 200 ? body[..200] : body;
        }
        catch (JsonException)
        {
            return body.Length > 200 ? body[..200] : body;
        }
    }

    private static string Random(int bytes) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    private static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string text)
    {
        string s = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}
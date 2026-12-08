using System.Text.Json;

namespace Balsoft.Hive.BDC.Hosting;

/// <summary>What Entra answered for a tenant ID: <see cref="Code"/> names the result for the wizard's text.</summary>
public sealed record TenantCheck(bool Ok, string Code, string TenantId);

/// <summary>Asks Entra whether a tenant exists: its OpenID Connect metadata names the tenant in the issuer.</summary>
public static class TenantLookup
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static async Task<TenantCheck> CheckAsync(string tenantId, CancellationToken ct)
    {
        string url = $"https://login.microsoftonline.com/{Uri.EscapeDataString(tenantId)}/v2.0/.well-known/openid-configuration";
        try
        {
            using var answer = await Http.GetAsync(url, ct);
            if (!answer.IsSuccessStatusCode) return new TenantCheck(false, "signInTenantUnknown", "");
            string? found = TenantOf(await answer.Content.ReadAsStringAsync(ct));
            return found is not null && string.Equals(found, tenantId, StringComparison.OrdinalIgnoreCase)
                ? new TenantCheck(true, "signInTenantOk", found)
                : new TenantCheck(false, "signInTenantUnknown", "");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new TenantCheck(false, "signInUnreachable", "");
        }
    }

    /// <summary>The tenant ID in the issuer of the metadata, or null.</summary>
    public static string? TenantOf(string metadata)
    {
        try
        {
            using var doc = JsonDocument.Parse(metadata);
            if (!doc.RootElement.TryGetProperty("issuer", out var issuer) || issuer.GetString() is not { } text) return null;
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Host != "login.microsoftonline.com") return null;
            string first = uri.AbsolutePath.Trim('/').Split('/')[0];
            return Guid.TryParse(first, out _) ? first : null;
        }
        catch (JsonException) { return null; }
    }
}

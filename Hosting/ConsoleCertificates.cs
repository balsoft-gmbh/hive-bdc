using System.Security.Cryptography.X509Certificates;

namespace Balsoft.Hive.BDC.Hosting;

/// <summary>A certificate the console can serve HTTPS with: thumbprint, subject, the DNS names it covers, expiry.</summary>
public sealed record CertificateInfo(string Thumbprint, string Subject, IReadOnlyList<string> DnsNames, DateTimeOffset Expires);

/// <summary>What the network address of the console checks: https, a port, a certificate of this machine for the name.</summary>
public static class ConsoleCertificates
{
    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";

    /// <summary>LocalMachine\My: certificates with a private key and Server Authentication; empty off Windows.</summary>
    public static IReadOnlyList<CertificateInfo> FromMachine()
    {
        if (!OperatingSystem.IsWindows()) return [];
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var list = new List<CertificateInfo>();
        foreach (var cert in store.Certificates)
        {
            using (cert)
            {
                bool server = cert.Extensions.OfType<X509EnhancedKeyUsageExtension>()
                    .Any(e => e.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>().Any(o => o.Value == ServerAuthentication));
                if (!cert.HasPrivateKey || !server) continue;
                var names = cert.Extensions.OfType<X509SubjectAlternativeNameExtension>().SelectMany(e => e.EnumerateDnsNames()).ToList();
                if (names.Count == 0 && cert.GetNameInfo(X509NameType.DnsName, false) is { Length: > 0 } cn) names.Add(cn);
                list.Add(new CertificateInfo(cert.Thumbprint, cert.Subject, names, new DateTimeOffset(cert.NotAfter.ToUniversalTime(), TimeSpan.Zero)));
            }
        }
        return list.OrderByDescending(c => c.Expires).ToList();
    }

    /// <summary>Whether the certificate names the host: exactly, or by a wildcard for one level.</summary>
    public static bool Covers(CertificateInfo cert, string host)
        => cert.DnsNames.Any(name => name.StartsWith("*.", StringComparison.Ordinal)
            ? host.IndexOf('.') is int dot and > 0 && string.Equals(host[(dot + 1)..], name[2..], StringComparison.OrdinalIgnoreCase)
            : string.Equals(name, host, StringComparison.OrdinalIgnoreCase));

    /// <summary>The address cleaned (no trailing slash) and the result code of its check.</summary>
    public static (bool Ok, string Code, string Address) Check(string? address, string? thumbprint, IReadOnlyList<CertificateInfo> certificates, DateTimeOffset now)
    {
        string clean = (address ?? "").Trim().TrimEnd('/');
        if (!Uri.TryCreate(clean, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.AbsolutePath != "/" || uri.Query.Length > 0)
            return (false, "consoleHttps", clean);
        if (uri.IsDefaultPort && !clean.EndsWith(":443", StringComparison.Ordinal)) return (false, "consolePort", clean);
        var cert = certificates.FirstOrDefault(c => string.Equals(c.Thumbprint, (thumbprint ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
        if (cert is null) return (false, "consoleCertificate", clean);
        if (cert.Expires <= now) return (false, "consoleExpired", clean);
        if (!Covers(cert, uri.Host)) return (false, "consoleName", clean);
        return (true, "consoleOk", clean);
    }
}

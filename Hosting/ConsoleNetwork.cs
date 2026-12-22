using System.Security.Cryptography.X509Certificates;

namespace Balsoft.Hive.BDC.Hosting;

/// <summary>
/// The Windows console reachable from the network (HiveBDC:Console:Address and CertificateThumbprint): HTTPS on every
/// address with a certificate from the machine store, and only with Entra sign-in, because without it every caller
/// would act with the service account's roles. Anything missing keeps the console on 127.0.0.1.
/// </summary>
public sealed record ConsoleNetwork(string Host, X509Certificate2 Certificate)
{
    public static ConsoleNetwork? From(string? address, string? thumbprint, int port, bool signIn, Func<string, X509Certificate2?> findCertificate,
        out string? problem)
    {
        problem = null;
        if (string.IsNullOrWhiteSpace(address)) return null;
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            problem = $"HiveBDC:Console:Address \"{address}\" is not an https address; the console stays on 127.0.0.1.";
            return null;
        }
        if (uri.Port != port)
        {
            problem = $"HiveBDC:Console:Address uses port {uri.Port}, the console listens on port {port}; the console stays on 127.0.0.1.";
            return null;
        }
        if (!signIn)
        {
            problem = "The console on the network needs Entra sign-in (HiveBDC:P2Plus:SignIn); the console stays on 127.0.0.1.";
            return null;
        }
        string wanted = (thumbprint ?? "").Replace(" ", "").Trim();
        var cert = wanted.Length == 0 ? null : findCertificate(wanted);
        if (cert is null)
        {
            problem = $"No certificate \"{wanted}\" in the machine store (HiveBDC:Console:CertificateThumbprint); the console stays on 127.0.0.1.";
            return null;
        }
        if (!cert.HasPrivateKey)
        {
            problem = $"The certificate \"{wanted}\" has no private key the service can use; the console stays on 127.0.0.1.";
            return null;
        }
        return new ConsoleNetwork(uri.Host, cert);
    }

    /// <summary>The console's address as a browser writes it: 443 is the default port of https and is left out.</summary>
    public static string Origin(string host, int port) => port == 443 ? $"https://{host}" : $"https://{host}:{port}";

    /// <summary>The certificate with this thumbprint from LocalMachine\My (Windows).</summary>
    public static X509Certificate2? FromMachineStore(string thumbprint)
    {
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        return store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, false).FirstOrDefault();
    }
}
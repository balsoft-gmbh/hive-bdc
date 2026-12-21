using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;

namespace Balsoft.Hive.BDC.App.Services;

/// <summary>
/// What the Web console page changes on this machine around a save (design 2026-12-17-dashboard-sets-everything-on-prem.md):
/// the service's read right on the certificate's key, as "Manage private keys" in certlm.msc gives it, and the inbound
/// firewall rule for the console's port. Each step answers null when it is done, else the reason in the user's words.
/// </summary>
public static class MachineSetup
{
    /// <summary>Read on the key for the service's own SID, whatever the logon account (design 2026-12-17-service-account-and-settings-race.md).</summary>
    public static string? GrantKeyRead(string thumbprint)
    {
        string name = ConsoleMachine.KeyReader(ServiceControl.ServiceName);
        try
        {
            using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly);
            using var certificate = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false).OfType<X509Certificate2>().FirstOrDefault();
            if (certificate is null) return "The certificate is no longer in the machine's store.";
            if (KeyFile(certificate) is not { } file) return "The private key of the certificate was not found on this machine.";
            var info = new FileInfo(file);
            var security = info.GetAccessControl();
            var sid = (SecurityIdentifier)new NTAccount(name).Translate(typeof(SecurityIdentifier));
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Read, AccessControlType.Allow));
            info.SetAccessControl(security);
            AppLog.Recovered("Granting the service read on the console certificate's key");
            return null;
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or UnauthorizedAccessException or PrivilegeNotHeldException or IOException or CryptographicException or InvalidOperationException)
        {
            AppLog.Failed("Granting the service read on the console certificate's key", ex.Message);
            return $"The service ({name}) could not get read access to the certificate's key: {ex.Message}";
        }
    }

    private static string? KeyFile(X509Certificate2 certificate)
    {
        using RSA? rsa = certificate.GetRSAPrivateKey();
        using ECDsa? ecdsa = rsa is null ? certificate.GetECDsaPrivateKey() : null;
        string? unique = rsa switch
        {
            RSACng cng => cng.Key.UniqueName,
            RSACryptoServiceProvider csp => csp.CspKeyContainerInfo.UniqueKeyContainerName,
            _ => ecdsa is ECDsaCng ec ? ec.Key.UniqueName : null,
        };
        if (string.IsNullOrEmpty(unique)) return null;
        string data = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        return new[] { Path.Combine(data, "Microsoft", "Crypto", "Keys"), Path.Combine(data, "Microsoft", "Crypto", "RSA", "MachineKeys"), Path.Combine(data, "Microsoft", "Crypto", "SystemKeys") }
            .Select(folder => Path.Combine(folder, unique)).FirstOrDefault(File.Exists);
    }

    public static string? ApplyFirewall(bool onNetwork, int port)
    {
        if (ConsoleMachine.ApplyFirewall(onNetwork, port, Netsh) is { } error)
        {
            AppLog.Failed("Setting the console's firewall rule", error);
            return $"The firewall rule \"{ConsoleMachine.FirewallRule}\" could not be set: {error}";
        }
        AppLog.Recovered("Setting the console's firewall rule");
        return null;
    }

    private static (int ExitCode, string Output) Netsh(string[] command)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (string argument in command) start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start)!;
            using var output = new MemoryStream();
            using var error = new MemoryStream();
            var reading = Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(output), process.StandardError.BaseStream.CopyToAsync(error));
            if (!process.WaitForExit(30_000) || !reading.Wait(5_000)) return (-1, "netsh did not answer within 30 seconds.");
            return (process.ExitCode, ConsoleMachine.ReadOutput([.. output.ToArray(), .. error.ToArray()], CultureInfo.CurrentCulture.TextInfo.OEMCodePage));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (-1, $"netsh could not run: {ex.Message}");
        }
    }
}
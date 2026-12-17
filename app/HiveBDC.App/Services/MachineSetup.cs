using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using Microsoft.Win32;

namespace Balsoft.Hive.BDC.App.Services;

/// <summary>
/// What the Web console page changes on this machine around a save (design 2026-12-17-dashboard-sets-everything-on-prem.md):
/// the service account's read right on the certificate's key, as "Manage private keys" in certlm.msc gives it, and the inbound
/// firewall rule for the console's port. Each step answers null when it is done, else the reason in the user's words.
/// </summary>
public static class MachineSetup
{
    public static string? ServiceAccount()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + ServiceControl.ServiceName);
        return key?.GetValue("ObjectName") as string;
    }

    public static string? GrantKeyRead(string thumbprint)
    {
        string? account = ServiceAccount();
        if (!ConsoleMachine.NeedsKeyGrant(account)) return null;
        string name = ConsoleMachine.AccountName(account!.Trim(), Environment.MachineName);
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
            AppLog.Recovered("Granting the service account read on the console certificate's key");
            return null;
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or UnauthorizedAccessException or PrivilegeNotHeldException or IOException or CryptographicException or InvalidOperationException)
        {
            AppLog.Failed("Granting the service account read on the console certificate's key", ex.Message);
            return $"The service account {name} could not get read access to the certificate's key: {ex.Message}";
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
        foreach (var command in ConsoleMachine.FirewallCommands(onNetwork, port))
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (string argument in command) start.ArgumentList.Add(argument);
            try
            {
                using var process = Process.Start(start)!;
                var error = process.StandardError.ReadToEndAsync();
                string output = process.StandardOutput.ReadToEnd() + error.Result;
                if (!process.WaitForExit(30_000)) return "netsh did not answer within 30 seconds.";
                if (!ConsoleMachine.FirewallCallOk(command, process.ExitCode, output))
                {
                    AppLog.Failed("Setting the console's firewall rule", output.Trim());
                    return $"The firewall rule \"{ConsoleMachine.FirewallRule}\" could not be set: {output.Trim()}";
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return $"netsh could not run: {ex.Message}";
            }
        }
        AppLog.Recovered("Setting the console's firewall rule");
        return null;
    }
}
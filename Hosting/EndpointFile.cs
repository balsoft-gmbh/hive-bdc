using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Balsoft.Hive.BDC.Configuration;

namespace Balsoft.Hive.BDC.Hosting;

/// <summary>
/// Writes the loopback API's endpoint file (port and token) so only administrators and the service can read it. The file is
/// created under a new name with its protected ACL in one step, then moved over the old name: a file a standard user put
/// there beforehand is replaced, never opened and written through.
/// </summary>
public static class EndpointFile
{
    public static void Write(string path, byte[] content)
    {
        string dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        string tmp = Path.Combine(dir, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            using (var stream = Create(tmp))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            FileSwap.MoveOver(tmp, path, TimeSpan.FromSeconds(2));
        }
        catch
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static FileStream Create(string path)
    {
        if (OperatingSystem.IsWindows())
            return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.ReadData, FileShare.None, 4096,
                FileOptions.None, AdministratorsOnly());
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
    }

    /// <summary>SYSTEM and the service's own account full control, Administrators read, nothing inherited from the folder.</summary>
    [SupportedOSPlatform("windows")]
    public static FileSecurity AdministratorsOnly()
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.Read, AccessControlType.Allow));
        using var self = WindowsIdentity.GetCurrent();
        if (self.User is { } user && user != system)
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }
}
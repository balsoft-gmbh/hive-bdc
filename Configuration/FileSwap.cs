namespace Balsoft.Hive.BDC.Configuration;

/// <summary>
/// Renames a finished temp file over its target. A rename never shows the target missing to other readers (File.Replace
/// does, for a while). Windows refuses it with access denied while another program has the target open without delete
/// sharing (the dashboard reading the file, the configuration reload, a virus scanner), so it is tried again until the
/// wait is over. Both measured on Windows Server on 2026-12-17.
/// </summary>
public static class FileSwap
{
    public static void MoveOver(string source, string target, TimeSpan wait)
    {
        var until = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                File.Move(source, target, overwrite: true);
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && DateTime.UtcNow < until)
            {
                Thread.Sleep(50);
            }
        }
    }
}
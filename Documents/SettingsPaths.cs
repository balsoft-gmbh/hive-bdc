namespace Balsoft.Hive.BDC.Documents;

/// <summary>
/// Texts that differ between the run modes. Pages are named the same in both (the Windows app has the console's sidebar
/// since 1.10.0: Outbound, Inbound, Connections), so only the way back for a document differs: the input folder on
/// Windows, Retry in the document history on an Azure instance.
/// </summary>
public static class SettingsPaths
{
    /// <summary>Set once at start by the Azure run mode.</summary>
    public static bool Azure { get; set; }

    public static string Pick(string windows, string azure) => Azure ? azure : windows;
}
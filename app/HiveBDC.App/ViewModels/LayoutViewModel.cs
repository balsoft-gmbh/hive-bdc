using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows.Media.Imaging;
using Balsoft.Hive.BDC.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace Balsoft.Hive.BDC.App.ViewModels;

/// <summary>A company with a letterhead, for the picker.</summary>
public sealed record LayoutCompany(string Code, string Shown);

/// <summary>An image of the letterhead (logo, badge); Preview is null for a type Windows does not show.</summary>
public sealed record LayoutImageRow(string Id, string Part, string ContentType, int Bytes, BitmapImage? Preview)
{
    public string Detail => $"{Part}, {ContentType}, {Bytes / 1024.0:0.#} KB";
}

/// <summary>A fixed text of the letterhead, as found and as edited.</summary>
public sealed partial class LayoutTextRow(string id, string part, string text) : ObservableObject
{
    public string Id { get; } = id;
    public string Part { get; } = part;
    public string Original { get; } = text;
    [ObservableProperty] private string _text = text;
}

/// <summary>
/// Backs SET UP > Layout (licence feature p2plus; design 2026-12-17-dashboard-sets-everything-on-prem.md, C 10): the letterhead
/// of a company as on the console's Layout page. Images are replaced, texts changed, the Word file downloaded or replaced;
/// the service keeps a backup of the file before each change.
/// </summary>
public sealed partial class LayoutViewModel : ObservableObject
{
    private readonly LoopbackClient _client;

    public LayoutViewModel(LoopbackClient client) => _client = client;

    [ObservableProperty] private IReadOnlyList<LayoutCompany> _companies = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasCompany))] private LayoutCompany? _company;
    [ObservableProperty] private string _file = "";
    [ObservableProperty] private IReadOnlyList<LayoutImageRow> _images = [];
    [ObservableProperty] private IReadOnlyList<LayoutTextRow> _texts = [];
    [ObservableProperty] private IReadOnlyList<string> _placeholders = [];
    [ObservableProperty] private bool _hasLayout;
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private bool _messageIsError;
    [ObservableProperty] private bool _isBusy;

    public bool HasCompany => Company is not null;

    private string CompanyQuery => "company=" + Uri.EscapeDataString(Company?.Code ?? "");

    public async Task LoadAsync()
    {
        var list = await _client.CallAsync(HttpMethod.Get, "/invoices/companies");
        if (!list.Ok)
        {
            Say(list.Code == "invoicesOff" ? "The licence does not include the invoices." : list.Message, error: true);
            return;
        }
        var before = Company;
        Companies = CompanyRow.From(list.Body).Select(c => new LayoutCompany(c.Code, c.Layout.Trim().Length > 0 ? $"{c.Shown}  ({c.Layout})" : $"{c.Shown}  (no layout set)")).ToList();
        Company = Companies.FirstOrDefault(c => c.Code == before?.Code) ?? Companies.FirstOrDefault();
        if (Company is not null && Equals(Company, before)) await ShowLayout();
    }

    async partial void OnCompanyChanged(LayoutCompany? value)
    {
        try { await ShowLayout(); }
        catch (Exception ex)
        {
            AppLog.Failed("Opening the layout of a company", ex.Message);
            Say(ex.Message, error: true);
        }
    }

    private async Task ShowLayout()
    {
        if (Company is null)
        {
            Clear();
            return;
        }
        var info = await _client.CallAsync(HttpMethod.Get, "/invoices/layout?" + CompanyQuery);
        if (!info.Ok || info.Body is not JsonObject body)
        {
            Clear();
            Say(info.Message, error: info.Code is not ("companyNoLayout" or "companyLayoutMissing"));
            return;
        }
        await Show(body);
        Say("", error: false);
    }

    private void Clear()
    {
        HasLayout = false;
        File = "";
        Images = [];
        Texts = [];
        Placeholders = [];
    }

    private async Task Show(JsonObject body)
    {
        HasLayout = true;
        File = (string?)body["file"] ?? "";
        var images = new List<LayoutImageRow>();
        foreach (var image in (body["images"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            string id = (string?)image["id"] ?? "";
            var bytes = await _client.CallAsync(HttpMethod.Get, $"/invoices/layout/image?{CompanyQuery}&id={Uri.EscapeDataString(id)}");
            images.Add(new LayoutImageRow(id, (string?)image["part"] ?? "", (string?)image["contentType"] ?? "", (int?)image["bytes"] ?? 0,
                bytes.Ok && bytes.Bytes.Length > 0 ? Picture(bytes.Bytes) : null));
        }
        Images = images;
        Texts = (body["texts"] as JsonArray)?.OfType<JsonObject>().Select(t => new LayoutTextRow((string?)t["id"] ?? "", (string?)t["part"] ?? "", (string?)t["text"] ?? "")).ToList() ?? [];
        Placeholders = (body["placeholders"] as JsonArray)?.Select(p => p?.ToString() ?? "").ToList() ?? [];
    }

    private static BitmapImage? Picture(byte[] bytes)
    {
        try
        {
            var picture = new BitmapImage();
            picture.BeginInit();
            picture.CacheOption = BitmapCacheOption.OnLoad;
            picture.StreamSource = new MemoryStream(bytes);
            picture.EndInit();
            picture.Freeze();
            return picture;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task Changed(ApiReply reply, string done)
    {
        if (!reply.Ok || reply.Body is not JsonObject body)
        {
            Say(reply.Message, error: true);
            return;
        }
        await Show(body);
        string? backup = (string?)body["backup"];
        Say(backup is null ? done : $"{done} The previous file is kept as {backup}.", error: false);
    }

    [RelayCommand]
    private async Task SaveTextsAsync()
    {
        if (IsBusy || Company is null) return;
        var changes = LayoutForm.ChangedTexts(Texts.Select(t => (t.Id, t.Original, t.Text)));
        if (changes.Count == 0)
        {
            Say("No text changed.", error: false);
            return;
        }
        IsBusy = true;
        try { await Changed(await _client.CallAsync(HttpMethod.Put, "/invoices/layout/texts?" + CompanyQuery, changes), "Texts saved."); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task ReplaceImageAsync(LayoutImageRow? image)
    {
        if (IsBusy || Company is null || image is null) return;
        var pick = new OpenFileDialog { Title = "The new image", Filter = "Images (*.png;*.jpg;*.jpeg;*.gif)|*.png;*.jpg;*.jpeg;*.gif" };
        if (pick.ShowDialog() != true) return;
        IsBusy = true;
        try
        {
            byte[] bytes = await System.IO.File.ReadAllBytesAsync(pick.FileName);
            await Changed(await _client.CallAsync(HttpMethod.Put, $"/invoices/layout/image?{CompanyQuery}&id={Uri.EscapeDataString(image.Id)}", raw: bytes), "Image replaced.");
        }
        catch (IOException ex) { Say(ex.Message, error: true); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task DownloadAsync()
    {
        if (IsBusy || Company is null || !HasLayout) return;
        var save = new SaveFileDialog { Title = "Save the layout", FileName = File, Filter = "Word document (*.docx)|*.docx" };
        if (save.ShowDialog() != true) return;
        IsBusy = true;
        try
        {
            var file = await _client.CallAsync(HttpMethod.Get, "/invoices/layout/file?" + CompanyQuery);
            if (!file.Ok || file.Bytes.Length == 0)
            {
                Say(file.Message, error: true);
                return;
            }
            await System.IO.File.WriteAllBytesAsync(save.FileName, file.Bytes);
            Say($"Saved as {save.FileName}.", error: false);
        }
        catch (IOException ex) { Say(ex.Message, error: true); }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task UploadAsync()
    {
        if (IsBusy || Company is null) return;
        var pick = new OpenFileDialog { Title = "The new layout", Filter = "Word document (*.docx)|*.docx" };
        if (pick.ShowDialog() != true) return;
        IsBusy = true;
        try
        {
            byte[] bytes = await System.IO.File.ReadAllBytesAsync(pick.FileName);
            await Changed(await _client.CallAsync(HttpMethod.Put, "/invoices/layout/file?" + CompanyQuery, raw: bytes), "Layout replaced.");
        }
        catch (IOException ex) { Say(ex.Message, error: true); }
        finally { IsBusy = false; }
    }

    private void Say(string text, bool error)
    {
        Message = text;
        MessageIsError = error;
    }
}
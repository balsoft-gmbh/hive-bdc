using System.Collections.ObjectModel;
using System.Net.Http;
using System.Text.Json.Nodes;
using Balsoft.Hive.BDC.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Balsoft.Hive.BDC.App.ViewModels;

/// <summary>A SQL Server connection under Connections the invoices can read from.</summary>
public sealed record SourceChoice(string Id, string Shown);

/// <summary>
/// Backs SET UP > Companies (licence feature p2plus; design 2026-12-17-dashboard-sets-everything-on-prem.md, C 10 and 11): the
/// companies of the invoices with the fields of the console's Companies page, and where the invoices come from. Save sends
/// the list and the source; the service checks the list as the console does and answers what is wrong.
/// </summary>
public sealed partial class CompaniesViewModel : ObservableObject
{
    private readonly LoopbackClient _client;
    private (string Connection, string Folder) _savedSource = ("", "");

    public CompaniesViewModel(LoopbackClient client) => _client = client;

    public ObservableCollection<CompanyRow> Companies { get; } = [];

    [ObservableProperty] private CompanyRow? _selected;
    [ObservableProperty] private IReadOnlyList<string> _problems = [];
    [ObservableProperty] private IReadOnlyList<SourceChoice> _sources = [];
    [ObservableProperty] private SourceChoice? _source;
    [ObservableProperty] private string _referenceFolder = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private bool _messageIsError;
    [ObservableProperty] private bool _isBusy;

    public bool HasSelected => Selected is not null;

    partial void OnSelectedChanged(CompanyRow? value) => OnPropertyChanged(nameof(HasSelected));

    public async Task LoadAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var list = await _client.CallAsync(HttpMethod.Get, "/invoices/companies");
            if (!list.Ok)
            {
                Say(list.Code == "invoicesOff" ? "The licence does not include the invoices." : list.Message, error: true);
                return;
            }
            Show(list.Body, Selected?.Code);
            var source = await _client.CallAsync(HttpMethod.Get, "/dashboard/invoices-source");
            if (source.Ok && source.Body is { } body)
            {
                Sources = new[] { new SourceChoice("", "None") }.Concat((body["connections"] as JsonArray)?.OfType<JsonObject>().Select(c => new SourceChoice(
                    (string?)c["id"] ?? "", $"{(string?)c["id"]}  ({(string?)c["server"]}, {(string?)c["database"]})")) ?? []).ToList();
                string connection = (string?)body["connection"] ?? "";
                Source = Sources.FirstOrDefault(s => string.Equals(s.Id, connection, StringComparison.OrdinalIgnoreCase)) ?? Sources[0];
                ReferenceFolder = (string?)body["referenceFolder"] ?? "";
                _savedSource = (Source.Id, ReferenceFolder);
            }
            Say("", error: false);
        }
        finally { IsBusy = false; }
    }

    private void Show(JsonNode? answer, string? keep)
    {
        Companies.Clear();
        foreach (var row in CompanyRow.From(answer)) Companies.Add(row);
        Problems = (answer?["problems"] as JsonArray)?.Select(p => p?.ToString() ?? "").Where(p => p.Length > 0).ToList() ?? [];
        Selected = Companies.FirstOrDefault(c => string.Equals(c.Code, keep, StringComparison.OrdinalIgnoreCase)) ?? Companies.FirstOrDefault();
    }

    [RelayCommand]
    private void AddCompany()
    {
        var row = new CompanyRow { Code = "NEW", FromP2Plus = true };
        Companies.Add(row);
        Selected = row;
    }

    [RelayCommand]
    private void RemoveCompany()
    {
        if (Selected is not { } row) return;
        int index = Companies.IndexOf(row);
        Companies.Remove(row);
        Selected = Companies.Count == 0 ? null : Companies[Math.Min(index, Companies.Count - 1)];
        Say($"{row.Code} is removed when you save.", error: false);
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var body = new JsonArray(Companies.Select(c => (JsonNode)c.ToJson()).ToArray());
            var saved = await _client.CallAsync(HttpMethod.Put, "/invoices/companies", body);
            if (!saved.Ok)
            {
                Problems = (saved.Body?["problems"] as JsonArray)?.Select(p => p?.ToString() ?? "").ToList() ?? [];
                Say(saved.Message, error: true);
                return;
            }
            Show(saved.Body, Selected?.Code);
            string connection = Source?.Id ?? "";
            if ((connection, ReferenceFolder.Trim()) != _savedSource)
            {
                var source = await _client.CallAsync(HttpMethod.Put, "/dashboard/invoices-source", new { connection, referenceFolder = ReferenceFolder.Trim() });
                if (!source.Ok)
                {
                    Say("The companies are saved. " + source.Message, error: true);
                    return;
                }
                _savedSource = (connection, ReferenceFolder.Trim());
                if ((bool?)source.Body?["restart"] == true)
                {
                    Say("Saved. Restarting the service for the new folder…", error: false);
                    var restart = await Task.Run(new ServiceControl().Restart);
                    Say(restart.Ok ? "Saved and restarted." : $"Saved, but the service did not restart: {restart.Message}", error: !restart.Ok);
                    return;
                }
            }
            Say("Saved.", error: false);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void Select(CompanyRow? row) => Selected = row;

    private void Say(string text, bool error)
    {
        Message = text;
        MessageIsError = error;
    }
}
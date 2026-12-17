using System.Diagnostics;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using Balsoft.Hive.BDC.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Balsoft.Hive.BDC.App.ViewModels;

/// <summary>A certificate of LocalMachine\My the console can serve HTTPS with.</summary>
public sealed record CertificateChoice(string Thumbprint, string Subject, string Names, string Expires)
{
    public string Shown => $"{Subject}  ({Names}, until {Expires})";
}

/// <summary>An app role the app registration lists, for the copy list on the page.</summary>
public sealed record RoleChoice(string Value, string DisplayName, string Description);

/// <summary>
/// Backs SET UP > Web console (design 2026-12-17-dashboard-sets-everything-on-prem.md, C 7 and 8): on or off, port, network
/// address and certificate, Entra sign-in. Save checks the draft in the service, gives the service account read on the key,
/// saves, sets the firewall rule and restarts the service, then shows where the console listens or why it does not.
/// </summary>
public sealed partial class ConsoleViewModel : ObservableObject
{
    private readonly LoopbackClient _client;
    private readonly ServiceControl _service = new();

    public ConsoleViewModel(LoopbackClient client) => _client = client;

    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string _port = "5090";
    [ObservableProperty] private string _host = "";
    [ObservableProperty] private IReadOnlyList<CertificateChoice> _certificates = [];
    [ObservableProperty] private CertificateChoice? _certificate;
    [ObservableProperty] private string _tenantId = "";
    [ObservableProperty] private string _clientId = "";
    [ObservableProperty] private IReadOnlyList<RoleChoice> _roles = [];
    [ObservableProperty] private string _state = "";
    [ObservableProperty] private string _stateText = "";
    [ObservableProperty] private string _url = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private bool _messageIsError;
    [ObservableProperty] private bool _isBusy;

    public bool OnNetwork => Host.Trim().Length > 0;

    public IReadOnlyList<string> RedirectUris => ConsoleMachine.RedirectUris(Host, Port);

    partial void OnHostChanged(string value)
    {
        OnPropertyChanged(nameof(OnNetwork));
        OnPropertyChanged(nameof(RedirectUris));
    }

    partial void OnPortChanged(string value) => OnPropertyChanged(nameof(RedirectUris));

    public async Task LoadAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var view = await _client.CallAsync(HttpMethod.Get, "/dashboard/console");
            if (!view.Ok)
            {
                Say(view.Message, error: true);
                return;
            }
            var certificates = await _client.CallAsync(HttpMethod.Get, "/dashboard/console/certificates");
            Certificates = (certificates.Body as JsonArray)?.OfType<JsonObject>().Select(c => new CertificateChoice(
                (string?)c["thumbprint"] ?? "", (string?)c["subject"] ?? "",
                string.Join(", ", (c["dnsNames"] as JsonArray)?.Select(n => n?.ToString()) ?? []),
                DateTimeOffset.TryParse((string?)c["expires"], out var until) ? until.ToLocalTime().ToString("d") : "")).ToList() ?? [];
            Apply(view.Body!);
            Say("", error: false);
        }
        finally { IsBusy = false; }
    }

    private void Apply(JsonNode view)
    {
        Enabled = (bool?)view["enabled"] ?? false;
        Port = ((int?)view["port"] ?? 5090).ToString();
        Host = (string?)view["host"] ?? "";
        string thumbprint = (string?)view["certificateThumbprint"] ?? "";
        Certificate = Certificates.FirstOrDefault(c => string.Equals(c.Thumbprint, thumbprint, StringComparison.OrdinalIgnoreCase));
        TenantId = (string?)view["tenantId"] ?? "";
        ClientId = (string?)view["clientId"] ?? "";
        Roles = (view["roles"] as JsonArray)?.OfType<JsonObject>()
            .Select(r => new RoleChoice((string?)r["value"] ?? "", (string?)r["displayName"] ?? "", (string?)r["description"] ?? "")).ToList() ?? [];
        ShowState((string?)view["state"]?["state"], (string?)view["state"]?["url"], (string?)view["state"]?["problem"]);
    }

    private void ShowState(string? state, string? url, string? problem)
    {
        State = state ?? "off";
        Url = state == "listening" ? url ?? "" : "";
        StateText = state switch
        {
            "listening" => $"The console answers on {url}",
            "failed" => $"The console did not start: {problem}",
            "starting" => "The console is starting.",
            _ => "The console is off.",
        };
        OnPropertyChanged(nameof(CanOpen));
    }

    public bool CanOpen => Url.Length > 0;

    private object Draft() => new
    {
        enabled = Enabled, port = int.TryParse(Port.Trim(), out int port) ? port : 0, host = Host.Trim(),
        certificateThumbprint = OnNetwork ? Certificate?.Thumbprint ?? "" : "", tenantId = TenantId.Trim(), clientId = ClientId.Trim(),
    };

    [RelayCommand]
    private async Task CheckAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var check = await _client.CallAsync(HttpMethod.Post, "/dashboard/console/check", Draft());
            Say(check.Ok ? "Everything checks out. Save to use it." : check.Message, error: !check.Ok);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var check = await _client.CallAsync(HttpMethod.Post, "/dashboard/console/check", Draft());
            if (!check.Ok)
            {
                Say(check.Message, error: true);
                return;
            }
            if (Enabled && OnNetwork && Certificate is { } certificate && await Task.Run(() => MachineSetup.GrantKeyRead(certificate.Thumbprint)) is { } keyProblem)
            {
                Say(keyProblem + " Nothing was saved.", error: true);
                return;
            }
            var saved = await _client.CallAsync(HttpMethod.Put, "/dashboard/console", Draft());
            if (!saved.Ok)
            {
                Say(saved.Message, error: true);
                return;
            }
            string? firewall = await Task.Run(() => MachineSetup.ApplyFirewall(Enabled && OnNetwork, int.Parse(Port.Trim())));
            Say("Saved. Restarting the service…", error: false);
            var restart = await Task.Run(_service.Restart);
            if (!restart.Ok)
            {
                Say($"Saved, but the service did not restart: {restart.Message} The change takes effect at its next start.", error: true);
                return;
            }
            var (state, url, problem) = await WaitForConsole();
            ShowState(state, url, problem);
            string result = state switch
            {
                "listening" => "Saved and restarted.",
                "failed" => "Saved and restarted, but the console did not start.",
                "off" => "Saved and restarted. The console is off.",
                _ => "Saved and restarted. The console has not answered yet.",
            };
            Say(firewall is null ? result : $"{result} {firewall}", error: state == "failed" || firewall is not null);
        }
        finally { IsBusy = false; }
    }

    /// <summary>The console's state after the restart, read from /status until it is no longer starting (30 seconds at most).</summary>
    private async Task<(string? State, string? Url, string? Problem)> WaitForConsole()
    {
        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            var status = await _client.GetStatusAsync();
            if (status is { Reachable: true, Data.Console: { State: not "starting" } console }) return (console.State, console.Url, console.Problem);
        }
        return ("starting", null, null);
    }

    [RelayCommand]
    private void OpenConsole()
    {
        if (!Uri.TryCreate(Url, UriKind.Absolute, out var address) || (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps)) return;
        try { Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception ex) { Say("No browser opened: " + ex.Message, error: true); }
    }

    [RelayCommand]
    private void Copy(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            Clipboard.SetText(text);
            Say($"Copied {text}", error: false);
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            Say("The clipboard is busy: " + ex.Message, error: true);
        }
    }

    private void Say(string text, bool error)
    {
        Message = text;
        MessageIsError = error;
    }
}
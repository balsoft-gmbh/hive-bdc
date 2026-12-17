using System.Net.Http;
using System.Text.Json.Nodes;
using Balsoft.Hive.BDC.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Balsoft.Hive.BDC.App.ViewModels;

/// <summary>A role of the app on a person, on or off on screen; Assignment is the Entra role assignment that grants it.</summary>
public sealed partial class RoleToggle(string role, bool wasOn, string assignment) : ObservableObject
{
    public string Role { get; } = role;
    public string Label { get; } = UsersViewModel.RoleLabel(role);
    public bool WasOn { get; } = wasOn;
    public string Assignment { get; } = assignment;
    [ObservableProperty] private bool _isOn = wasOn;
}

/// <summary>A company a person may see, on or off on screen.</summary>
public sealed partial class CompanyToggle(string code, string name, bool isOn) : ObservableObject
{
    public string Code { get; } = code;
    public string Shown { get; } = name.Length > 0 ? $"{code}  {name}" : code;
    [ObservableProperty] private bool _isOn = isOn;
}

/// <summary>A person, group or Windows account with roles or companies; New until the first save.</summary>
public sealed record PersonRow(string Id, string Name, string Mail, bool Group, IReadOnlyList<(string Role, string Assignment)> Roles, IReadOnlyList<string>? Companies, bool New)
{
    public string RolesText => Roles.Count == 0 ? "No role" : string.Join(", ", Roles.Select(r => UsersViewModel.RoleLabel(r.Role)));
    public string Detail => Group ? "Group" : Mail;
}

/// <summary>A person or group Entra found for "Find people".</summary>
public sealed record PersonHit(string Id, string Name, string Mail);

/// <summary>
/// Backs SET UP > Users and roles (design 2026-12-17-dashboard-sets-everything-on-prem.md, C 9): without Entra sign-in the
/// Windows accounts per role and their companies; with it the people and groups of the app registration, after the
/// administrator signs in to Entra in the browser. Roles change at once on save, companies per person too.
/// </summary>
public sealed partial class UsersViewModel : ObservableObject
{
    private readonly LoopbackClient _client;
    private string _session = "";
    private List<(string Code, string Name)> _companies = [];

    public UsersViewModel(LoopbackClient client) => _client = client;

    [ObservableProperty] private bool _isEntra;
    [ObservableProperty] private bool _needsSignIn;
    [ObservableProperty] private string _signedInAs = "";
    [ObservableProperty] private bool _canEdit;
    [ObservableProperty] private bool _refused;
    [ObservableProperty] private IReadOnlyList<string> _roles = [];
    [ObservableProperty] private IReadOnlyList<PersonRow> _people = [];
    [ObservableProperty] private PersonRow? _selected;
    [ObservableProperty] private IReadOnlyList<RoleToggle> _roleToggles = [];
    [ObservableProperty] private IReadOnlyList<CompanyToggle> _companyToggles = [];
    [ObservableProperty] private bool _allCompanies = true;
    [ObservableProperty] private bool _hasCompanies;
    [ObservableProperty] private string _newAccount = "";
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private IReadOnlyList<PersonHit> _hits = [];
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private bool _messageIsError;
    [ObservableProperty] private bool _isBusy;

    public bool HasSelected => Selected is not null;

    public static string RoleLabel(string role) => role switch
    {
        "FinanceManager" => "Finance manager",
        "FinanceUser" => "Finance user",
        _ => role,
    };

    private string SessionQuery(char join) => IsEntra && _session.Length > 0 ? $"{join}session={Uri.EscapeDataString(_session)}" : "";

    public async Task LoadAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try { await Reload(keep: Selected?.Id); }
        finally { IsBusy = false; }
    }

    private async Task Reload(string? keep)
    {
        var answer = await _client.CallAsync(HttpMethod.Get, "/dashboard/users" + SessionQuery('?'));
        if (!answer.Reachable || answer.Body is not JsonObject body)
        {
            Say(answer.Message, error: true);
            return;
        }
        IsEntra = (string?)body["mode"] == "entra";
        NeedsSignIn = (bool?)body["needsSignIn"] ?? false;
        if (NeedsSignIn) _session = "";
        CanEdit = (bool?)body["canEdit"] ?? false;
        Refused = (bool?)body["itMustDo"] ?? false;
        Roles = (body["roles"] as JsonArray)?.Select(r => r?.ToString() ?? "").ToList() ?? [];
        _companies = (body["companies"] as JsonArray)?.OfType<JsonObject>().Select(c => ((string?)c["code"] ?? "", (string?)c["name"] ?? "")).ToList() ?? [];
        HasCompanies = _companies.Count > 0;
        People = (body["people"] as JsonArray)?.OfType<JsonObject>().Select(p => new PersonRow(
            (string?)p["id"] ?? "", (string?)p["name"] ?? "", (string?)p["mail"] ?? "", (bool?)p["group"] ?? false,
            (p["roles"] as JsonArray)?.OfType<JsonObject>().Select(r => ((string?)r["role"] ?? "", (string?)r["assignment"] ?? "")).ToList() ?? [],
            p["companies"] is JsonArray list ? list.Select(c => c?.ToString() ?? "").ToList() : null, New: false)).ToList() ?? [];
        Selected = People.FirstOrDefault(p => string.Equals(p.Id, keep, StringComparison.OrdinalIgnoreCase));
    }

    partial void OnSelectedChanged(PersonRow? value)
    {
        OnPropertyChanged(nameof(HasSelected));
        RoleToggles = value is null ? [] : Roles.Select(role =>
        {
            var held = value.Roles.FirstOrDefault(r => r.Role == role);
            return new RoleToggle(role, held.Role is not null, held.Assignment ?? "");
        }).ToList();
        AllCompanies = value?.Companies is null;
        CompanyToggles = _companies.Select(c => new CompanyToggle(c.Code, c.Name, value?.Companies?.Contains(c.Code, StringComparer.OrdinalIgnoreCase) == true)).ToList();
    }

    [RelayCommand]
    private async Task SignInAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            Say("Sign in in the browser window that opened.", error: false);
            DashboardSignIn.Result result;
            try { result = await DashboardSignIn.RunAsync(_client, CancellationToken.None); }
            catch (Exception ex) when (ex is System.Net.HttpListenerException or System.ComponentModel.Win32Exception or InvalidOperationException or ObjectDisposedException)
            {
                AppLog.Failed("Signing in to Entra for Users and roles", ex.Message);
                Say("The sign-in could not start: " + ex.Message, error: true);
                return;
            }
            if (result.Session is null)
            {
                Say(result.Problem, error: true);
                return;
            }
            _session = result.Session;
            SignedInAs = $"Signed in as {result.Name}";
            Say($"Signed in as {result.Name}.", error: false);
            await Reload(keep: null);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void AddAccount()
    {
        string account = NewAccount.Trim();
        if (account.Length == 0) return;
        Pick(new PersonHit(account, account, ""));
        NewAccount = "";
    }

    [RelayCommand]
    private async Task FindAsync()
    {
        if (IsBusy || SearchText.Trim().Length < 2) return;
        IsBusy = true;
        try
        {
            var found = await _client.CallAsync(HttpMethod.Get, $"/dashboard/users/search?q={Uri.EscapeDataString(SearchText.Trim())}" + SessionQuery('&'));
            if (!found.Ok || found.Body is not JsonArray list)
            {
                Say(found.Message, error: true);
                return;
            }
            Hits = list.OfType<JsonObject>().Select(h => new PersonHit((string?)h["id"] ?? "", (string?)h["name"] ?? "", (string?)h["mail"] ?? "")).ToList();
            Say(Hits.Count == 0 ? "Nobody found." : "", error: false);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void Pick(PersonHit? hit)
    {
        if (hit is null) return;
        var known = People.FirstOrDefault(p => string.Equals(p.Id, hit.Id, StringComparison.OrdinalIgnoreCase));
        if (known is null)
        {
            known = new PersonRow(hit.Id, hit.Name, hit.Mail, false, [], null, New: true);
            People = People.Append(known).ToList();
        }
        Selected = known;
        Hits = [];
        Say($"Pick the roles of {known.Name} and save.", error: false);
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (IsBusy || Selected is not { } person) return;
        IsBusy = true;
        try
        {
            foreach (var role in RoleToggles.Where(r => r.IsOn != r.WasOn))
            {
                ApiReply reply = role.IsOn
                    ? await _client.CallAsync(HttpMethod.Post, "/dashboard/users/roles" + SessionQuery('?'),
                        IsEntra ? new { principalId = person.Id, role = role.Role } : new { account = person.Id, role = role.Role })
                    : await _client.CallAsync(HttpMethod.Delete, IsEntra
                        ? $"/dashboard/users/roles?assignment={Uri.EscapeDataString(role.Assignment)}" + SessionQuery('&')
                        : $"/dashboard/users/roles?account={Uri.EscapeDataString(person.Id)}&role={Uri.EscapeDataString(role.Role)}");
                if (!reply.Ok)
                {
                    Say(reply.Message, error: true);
                    await Reload(person.Id);
                    return;
                }
            }
            var chosen = CompanyToggles.Where(c => c.IsOn).Select(c => c.Code).ToList();
            bool companiesChanged = HasCompanies && (AllCompanies != (person.Companies is null)
                || (!AllCompanies && !chosen.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual((person.Companies ?? []).Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase)));
            if (companiesChanged)
            {
                object body = IsEntra
                    ? new { principalId = person.Id, name = person.Name, all = AllCompanies, companies = AllCompanies ? null : chosen }
                    : new { account = person.Id, name = person.Name, all = AllCompanies, companies = AllCompanies ? null : chosen };
                var reply = await _client.CallAsync(HttpMethod.Put, "/dashboard/users/companies", body);
                if (!reply.Ok)
                {
                    Say(reply.Message, error: true);
                    return;
                }
            }
            Say($"Saved for {person.Name}.", error: false);
            await Reload(person.Id);
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void Select(PersonRow? row) => Selected = row;

    private void Say(string text, bool error)
    {
        Message = text;
        MessageIsError = error;
    }
}
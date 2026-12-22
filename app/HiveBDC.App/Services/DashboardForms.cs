using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;

namespace Balsoft.Hive.BDC.App.Services;

/// <summary>
/// The answer of a dashboard page's call: the status, the JSON body (null for a file or an empty answer), the bytes and the
/// content type of a file, or why the service could not be reached.
/// </summary>
public sealed record ApiReply(int Status, JsonNode? Body, byte[] Bytes, string? ContentType, bool Reachable, string? Error)
{
    private JsonObject? Object => Body as JsonObject;

    public bool Ok => Reachable && Status is >= 200 and < 300 && (Object?["ok"] is not JsonValue ok || !ok.TryGetValue(out bool value) || value);

    /// <summary>The service's own words for a refusal, else the transport problem.</summary>
    public string Message
        => (string?)Object?["message"] ?? (string?)Object?["error"] ?? (Object?["problems"] as JsonArray)?.FirstOrDefault()?.ToString()
           ?? Error ?? $"The service answered {Status}.";

    public string Code => (string?)Object?["code"] ?? "";

    public string Field => (string?)Object?["field"] ?? "";
}

/// <summary>What the Web console page changes on this machine besides the settings: the firewall rule and the key right.</summary>
public static class ConsoleMachine
{
    public const string FirewallRule = "Hive BDC console";

    /// <summary>
    /// The redirect URIs of the app registration, built from the draft as the service builds them from the saved address:
    /// the console on the network first, then the two loopback ones the dashboard's own sign-in uses.
    /// </summary>
    public static IReadOnlyList<string> RedirectUris(string host, string port)
    {
        string[] loopback = ["http://localhost/signin", "http://127.0.0.1/signin"];
        string name = host.Trim();
        return name.Length > 0 && int.TryParse(port.Trim(), out int number) && number is > 0 and < 65536
            ? [(number == 443 ? $"https://{name}" : $"https://{name}:{number}") + "/signin", .. loopback]
            : loopback;
    }

    /// <summary>
    /// Leaves one inbound rule for the console's port on the domain profile, or none while the console is not on the
    /// network. Null when done, else what netsh said. Only exit codes count, netsh answers in the language of Windows:
    /// show exits 0 when the rule exists and 1 when it does not.
    /// </summary>
    public static string? ApplyFirewall(bool onNetwork, int port, Func<string[], (int ExitCode, string Output)> netsh)
    {
        string[] Command(string verb, params string[] more) => ["advfirewall", "firewall", verb, "rule", $"name={FirewallRule}", .. more];

        var (found, answer) = netsh(Command("show"));
        if (found is not (0 or 1)) return answer.Trim();
        if (found == 0)
        {
            var (deleted, output) = netsh(Command("delete"));
            if (deleted != 0) return output.Trim();
        }
        if (!onNetwork) return null;
        var (added, result) = netsh(Command("add", "dir=in", "action=allow", "protocol=TCP", $"localport={port}", "profile=domain"));
        return added == 0 ? null : result.Trim();
    }

    /// <summary>netsh writes UTF-8 on some Windows versions and the OEM code page on others.</summary>
    public static string ReadOutput(byte[] output, int oemCodePage)
    {
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(output);
        }
        catch (DecoderFallbackException)
        {
            return (CodePagesEncodingProvider.Instance.GetEncoding(oemCodePage) ?? Encoding.Latin1).GetString(output);
        }
    }

    /// <summary>
    /// Who gets read on the certificate's key: the service's own SID, which Setup puts into its token for any logon account,
    /// so the console keeps its key when the account changes later.
    /// </summary>
    public static string KeyReader(string serviceName) => @"NT SERVICE\" + serviceName;
}

/// <summary>The answer Entra sends back to the dashboard's loopback listener.</summary>
public sealed record SignInAnswer(string? Code, string? State, string? Error, string? ErrorDescription)
{
    public static SignInAnswer Parse(string query)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            string key = Uri.UnescapeDataString((eq < 0 ? pair : pair[..eq]).Replace('+', ' '));
            string value = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
            values.TryAdd(key, value);
        }
        return new SignInAnswer(values.GetValueOrDefault("code"), values.GetValueOrDefault("state"), values.GetValueOrDefault("error"),
            values.GetValueOrDefault("error_description"));
    }
}

/// <summary>One seller field of a company: the BT term of EN 16931 and its label, as on the console's Companies page.</summary>
public sealed record SellerTerm(string Term, string Label);

/// <summary>One seller field on screen.</summary>
public sealed class SellerValue : Observable
{
    private string _value = "";

    public SellerValue(SellerTerm term) => Term = term;

    public SellerTerm Term { get; }

    public string Value
    {
        get => _value;
        set => Set(ref _value, value ?? "");
    }
}

/// <summary>A company of the invoices as the Companies page edits it; the fields the page does not show travel back unchanged.</summary>
public sealed class CompanyRow : Observable
{
    public static readonly SellerTerm[] SellerTerms =
    [
        new("BT-27", "Name"), new("BT-35", "Street"), new("BT-38", "Postcode"), new("BT-37", "City"), new("BT-40", "Country code"),
        new("BT-31", "VAT ID"), new("BT-32", "Tax number"), new("BT-30", "Register number"), new("BT-33", "Legal details"),
        new("BT-41", "Contact"), new("BT-42", "Contact phone"), new("BT-43", "Contact e-mail"), new("BT-84", "IBAN"), new("BT-86", "BIC"),
    ];

    private static readonly string[] ShownOnly = ["importNames", "layoutFound", "problems", "messages"];

    private readonly JsonObject _source;
    private string _code = "", _name = "", _match = "", _layout = "", _numberPattern = "", _color = "";
    private bool _fromP2Plus;

    public CompanyRow() : this(new JsonObject()) { }

    private CompanyRow(JsonObject source)
    {
        _source = source;
        Seller = SellerTerms.Select(t => new SellerValue(t)).ToList();
    }

    public string Code { get => _code; set => Set(ref _code, value ?? ""); }
    public string Name { get => _name; set => Set(ref _name, value ?? ""); }

    /// <summary>The names in the ERP's invoices that mean this company, one per line.</summary>
    public string Match { get => _match; set => Set(ref _match, value ?? ""); }

    public string Layout { get => _layout; set => Set(ref _layout, value ?? ""); }
    public string NumberPattern { get => _numberPattern; set => Set(ref _numberPattern, value ?? ""); }
    public string Color { get => _color; set => Set(ref _color, value ?? ""); }
    public bool FromP2Plus { get => _fromP2Plus; set => Set(ref _fromP2Plus, value); }
    public List<SellerValue> Seller { get; }

    public IReadOnlyList<string> Problems => (_source["problems"] as JsonArray)?.Select(p => p?.ToString() ?? "").Where(p => p.Length > 0).ToList() ?? [];

    public string Shown => Name.Trim().Length > 0 ? $"{Code}  {Name}" : Code;

    public static List<CompanyRow> From(JsonNode? answer)
        => (answer?["companies"] as JsonArray)?.OfType<JsonObject>().Select(c =>
        {
            var row = new CompanyRow((JsonObject)c.DeepClone())
            {
                Code = (string?)c["code"] ?? "", Name = (string?)c["name"] ?? "",
                Match = string.Join(Environment.NewLine, (c["match"] as JsonArray)?.Select(m => m?.ToString()) ?? []),
                Layout = (string?)c["layout"] ?? "", NumberPattern = (string?)c["numberPattern"] ?? "", Color = (string?)c["color"] ?? "",
                FromP2Plus = (c["connectors"] as JsonArray)?.Any(x => string.Equals(x?.ToString(), "p2plus", StringComparison.OrdinalIgnoreCase)) == true,
            };
            foreach (var seller in row.Seller) seller.Value = (string?)c["seller"]?[seller.Term.Term] ?? "";
            return row;
        }).ToList() ?? [];

    /// <summary>The company as PUT /invoices/companies reads it; the seller fields the page has no input for stay as they were.</summary>
    public JsonObject ToJson()
    {
        var json = (JsonObject)_source.DeepClone();
        foreach (string key in ShownOnly) json.Remove(key);
        json["code"] = Code.Trim();
        json["name"] = Name.Trim();
        json["match"] = new JsonArray(Match.Split('\n').Select(m => m.Trim()).Where(m => m.Length > 0).Select(m => (JsonNode)JsonValue.Create(m)!).ToArray());
        json["layout"] = Layout.Trim();
        json["numberPattern"] = NumberPattern.Trim();
        json["color"] = Color.Trim();
        var connectors = ((json["connectors"] as JsonArray)?.Select(x => x?.ToString() ?? "") ?? [])
            .Where(x => !string.Equals(x, "p2plus", StringComparison.OrdinalIgnoreCase)).ToList();
        if (FromP2Plus) connectors.Add("p2plus");
        json["connectors"] = new JsonArray(connectors.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
        var seller = json["seller"] as JsonObject ?? new JsonObject();
        foreach (var value in Seller) seller[value.Term.Term] = value.Value.Trim();
        json["seller"] = seller;
        return json;
    }

    protected override void Changed(string? name)
    {
        if (name is nameof(Code) or nameof(Name)) Raise(nameof(Shown));
    }
}

/// <summary>The texts of a letterhead the page changed, as PUT /invoices/layout/texts takes them.</summary>
public static class LayoutForm
{
    public static Dictionary<string, string> ChangedTexts(IEnumerable<(string Id, string Original, string Edited)> texts)
        => texts.Where(t => !string.Equals(t.Original, t.Edited, StringComparison.Ordinal)).ToDictionary(t => t.Id, t => t.Edited, StringComparer.Ordinal);
}

/// <summary>Property change for the plain classes the tests run on any platform.</summary>
public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Raise(name);
        Changed(name);
    }

    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected virtual void Changed(string? name) { }
}
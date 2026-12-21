using System.Text.Json.Nodes;
using Balsoft.Hive.BDC.App.Services;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>
/// The parts of the dashboard's Web console, Users and roles, Companies and Layout pages that run without Windows
/// (design 2026-12-17-dashboard-sets-everything-on-prem.md): the firewall rule, the key right, the sign-in answer and the forms.
/// </summary>
public sealed class DashboardFormsTests
{
    private const string NoRuleInGerman = "Keine Regeln stimmen mit den angegebenen Kriterien überein.";

    /// <summary>netsh with one rule or none; the texts are German, so nothing may depend on them.</summary>
    private sealed class FakeNetsh(bool ruleExists, string? failing = null)
    {
        public List<string> Verbs { get; } = [];
        public string[] Added { get; private set; } = [];
        public bool RuleExists { get; private set; } = ruleExists;

        public (int ExitCode, string Output) Run(string[] command)
        {
            string verb = command[2];
            Verbs.Add(verb);
            Assert.Equal(["advfirewall", "firewall", verb, "rule", "name=Hive BDC console"], command[..5]);
            if (verb == failing) return (1, "Der angeforderte Vorgang erfordert erhöhte Rechte.\r\n");
            if (verb == "add")
            {
                Added = command;
                RuleExists = true;
                return (0, "OK.");
            }
            if (!RuleExists) return (1, NoRuleInGerman);
            if (verb == "delete") RuleExists = false;
            return (0, "OK.");
        }
    }

    [Fact]
    public void WithoutARuleTheFirstSaveAddsItOnAGermanWindows()
    {
        var netsh = new FakeNetsh(ruleExists: false);

        Assert.Null(ConsoleMachine.ApplyFirewall(onNetwork: true, 5091, netsh.Run));

        Assert.Equal(["show", "add"], netsh.Verbs);
        Assert.True(netsh.RuleExists);
        Assert.Equal(["dir=in", "action=allow", "protocol=TCP", "localport=5091", "profile=domain"], netsh.Added[5..]);
    }

    [Fact]
    public void AnExistingRuleIsReplacedForTheNewPort()
    {
        var netsh = new FakeNetsh(ruleExists: true);

        Assert.Null(ConsoleMachine.ApplyFirewall(onNetwork: true, 5092, netsh.Run));

        Assert.Equal(["show", "delete", "add"], netsh.Verbs);
        Assert.Contains("localport=5092", netsh.Added);
    }

    [Theory]
    [InlineData(true, new[] { "show", "delete" })]
    [InlineData(false, new[] { "show" })]
    public void LocalOnlyOrOffLeavesNoRule(bool ruleExists, string[] verbs)
    {
        var netsh = new FakeNetsh(ruleExists);

        Assert.Null(ConsoleMachine.ApplyFirewall(onNetwork: false, 5090, netsh.Run));

        Assert.Equal(verbs, netsh.Verbs);
        Assert.False(netsh.RuleExists);
    }

    [Theory]
    [InlineData("delete", new[] { "show", "delete" })]
    [InlineData("add", new[] { "show", "delete", "add" })]
    public void AFailedDeleteOrAddIsReportedAndStops(string failing, string[] verbs)
    {
        var netsh = new FakeNetsh(ruleExists: true, failing);

        Assert.Equal("Der angeforderte Vorgang erfordert erhöhte Rechte.", ConsoleMachine.ApplyFirewall(onNetwork: true, 5090, netsh.Run));
        Assert.Equal(verbs, netsh.Verbs);
    }

    [Fact]
    public void NetshThatDoesNotRunIsReportedBeforeAnyChange()
    {
        var calls = new List<string>();

        Assert.Equal("netsh could not run", ConsoleMachine.ApplyFirewall(true, 5090, command =>
        {
            calls.Add(command[2]);
            return (-1, "netsh could not run");
        }));
        Assert.Equal(["show"], calls);
    }

    [Fact]
    public void TheOutputOfNetshIsReadInUtf8AndInTheOemCodePage()
    {
        Assert.Equal(NoRuleInGerman, ConsoleMachine.ReadOutput(System.Text.Encoding.UTF8.GetBytes(NoRuleInGerman), 850));
        byte[] oem = System.Text.CodePagesEncodingProvider.Instance.GetEncoding(850)!.GetBytes(NoRuleInGerman);
        Assert.Equal(NoRuleInGerman, ConsoleMachine.ReadOutput(oem, 850));
    }

    [Fact]
    public void TheRedirectUrisFollowTheDraftAddressAsTheServiceBuildsIt()
    {
        Assert.Equal(["https://bdc.example.local:5091/signin", "http://localhost/signin", "http://127.0.0.1/signin"],
            ConsoleMachine.RedirectUris(" bdc.example.local ", "5091"));
        Assert.Equal("https://bdc.example.local:443/signin", ConsoleMachine.RedirectUris("bdc.example.local", "443")[0]);
    }

    [Theory]
    [InlineData("", "5091")]
    [InlineData("bdc.example.local", "")]
    [InlineData("bdc.example.local", "port")]
    [InlineData("bdc.example.local", "70000")]
    public void WithoutAUsableAddressOnlyTheLoopbackUrisAreListed(string host, string port)
        => Assert.Equal(["http://localhost/signin", "http://127.0.0.1/signin"], ConsoleMachine.RedirectUris(host, port));

    [Theory]
    [InlineData("HiveBDC", @"NT SERVICE\HiveBDC")]
    [InlineData("HiveBDC-Test", @"NT SERVICE\HiveBDC-Test")]
    public void TheCertificateKeyGoesToTheServiceSidWhateverTheLogonAccount(string service, string reader)
        => Assert.Equal(reader, ConsoleMachine.KeyReader(service));

    [Fact]
    public void TheSignInAnswerIsReadFromTheQuery()
    {
        var answer = SignInAnswer.Parse("?code=0.AX%2Bab&state=s1&session_state=x");
        Assert.Equal(("0.AX+ab", "s1", null, null), (answer.Code, answer.State, answer.Error, answer.ErrorDescription));

        var refused = SignInAnswer.Parse("error=access_denied&error_description=The+user+cancelled.&state=s2");
        Assert.Equal(("access_denied", "The user cancelled.", "s2"), (refused.Error, refused.ErrorDescription, refused.State));
        Assert.Null(refused.Code);
    }

    [Fact]
    public void ACompanyGoesBackWithTheFieldsThePageDoesNotShow()
    {
        var answer = JsonNode.Parse("""
            { "companies": [ { "code": "MB", "name": "Company GmbH", "match": ["Company", "Company GmbH"], "layout": "mb.docx",
              "numberPattern": "", "color": "#AA3300", "connectors": ["p2plus"], "seller": { "BT-27": "Company GmbH", "BT-99": "kept" },
              "importNames": ["one"], "layoutFound": true, "problems": ["The layout is missing."], "messages": [] } ] }
            """);

        var row = Assert.Single(CompanyRow.From(answer));
        Assert.Equal("Company\nCompany GmbH".Replace("\n", Environment.NewLine), row.Match);
        Assert.True(row.FromP2Plus);
        Assert.Equal("Company GmbH", row.Seller.Single(s => s.Term.Term == "BT-27").Value);
        Assert.Equal(["The layout is missing."], row.Problems);

        row.Name = "  Company Two GmbH ";
        row.Match = "Company Two\r\n\r\n  Two ";
        row.FromP2Plus = false;
        row.Seller.Single(s => s.Term.Term == "BT-31").Value = " DE123456789 ";
        var json = row.ToJson();

        Assert.Equal("Company Two GmbH", (string?)json["name"]);
        Assert.Equal(["Company Two", "Two"], json["match"]!.AsArray().Select(m => (string?)m));
        Assert.Empty(json["connectors"]!.AsArray());
        Assert.Equal("DE123456789", (string?)json["seller"]!["BT-31"]);
        Assert.Equal("kept", (string?)json["seller"]!["BT-99"]);
        Assert.Equal("mb.docx", (string?)json["layout"]);
        foreach (string shownOnly in new[] { "importNames", "layoutFound", "problems", "messages" })
            Assert.False(json.ContainsKey(shownOnly), shownOnly);
    }

    [Fact]
    public void ANewCompanyTurnsOnP2PlusAndListsItsCodeAndName()
    {
        var row = new CompanyRow { Code = "XY" };
        var seen = new List<string?>();
        row.PropertyChanged += (_, e) => seen.Add(e.PropertyName);
        row.Name = "Other GmbH";
        row.FromP2Plus = true;

        Assert.Equal("XY  Other GmbH", row.Shown);
        Assert.Contains(nameof(CompanyRow.Shown), seen);
        Assert.Equal(["p2plus"], row.ToJson()["connectors"]!.AsArray().Select(c => (string?)c));
    }

    [Fact]
    public void OnlyChangedLetterheadTextsAreSent()
    {
        var changed = LayoutForm.ChangedTexts([("t1", "Company GmbH", "Company GmbH"), ("t2", "Street 1", "Street 2"), ("t3", "a", "")]);

        Assert.Equal(new Dictionary<string, string> { ["t2"] = "Street 2", ["t3"] = "" }, changed);
    }

    [Theory]
    [InlineData(200, """{"ok":false,"code":"consolePortTaken","field":"port","message":"Port 5091 is used by sqlservr (4711)."}""", false, "consolePortTaken")]
    [InlineData(200, """{"ok":true,"code":"consoleOk"}""", true, "consoleOk")]
    [InlineData(200, """[{"thumbprint":"AB"}]""", true, "")]
    [InlineData(404, """{"error":"not found","code":"invoicesOff"}""", false, "invoicesOff")]
    public void AReplyIsOkOnlyWhenTheServiceSaysSo(int status, string body, bool ok, string code)
    {
        var reply = new ApiReply(status, JsonNode.Parse(body), [], "application/json", true, null);

        Assert.Equal((ok, code), (reply.Ok, reply.Code));
        if (!ok) Assert.NotEmpty(reply.Message);
    }

    [Fact]
    public void ANotReachableServiceIsNeverOk()
    {
        var reply = new ApiReply(0, null, [], null, false, "Service not reachable.");

        Assert.False(reply.Ok);
        Assert.Equal("Service not reachable.", reply.Message);
    }
}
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
    [Fact]
    public void OnTheNetworkTheRuleIsReplacedForTheNewPortOnTheDomainProfile()
    {
        var commands = ConsoleMachine.FirewallCommands(onNetwork: true, 5091);

        Assert.Equal(2, commands.Count);
        Assert.Equal(["advfirewall", "firewall", "delete", "rule", "name=Hive BDC console"], commands[0]);
        Assert.Contains("localport=5091", commands[1]);
        Assert.Contains("profile=domain", commands[1]);
        Assert.Contains("dir=in", commands[1]);
        Assert.Equal("add", commands[1][2]);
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

    [Fact]
    public void LocalOnlyOrOffRemovesTheRule()
    {
        var commands = ConsoleMachine.FirewallCommands(onNetwork: false, 5090);

        Assert.Equal("delete", Assert.Single(commands)[2]);
    }

    [Theory]
    [InlineData("delete", 1, "No rules match the specified criteria.", true)]
    [InlineData("delete", 0, "Deleted 1 rule(s).", true)]
    [InlineData("add", 1, "The requested operation requires elevation (Run as administrator).", false)]
    [InlineData("delete", 1, "The requested operation requires elevation (Run as administrator).", false)]
    public void AMissingRuleIsNoErrorWhenDeleting(string verb, int exitCode, string output, bool ok)
        => Assert.Equal(ok, ConsoleMachine.FirewallCallOk(["advfirewall", "firewall", verb, "rule"], exitCode, output));

    [Theory]
    [InlineData("LocalSystem", false)]
    [InlineData(@".\LocalSystem", false)]
    [InlineData(@"NT AUTHORITY\SYSTEM", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData(@"NT AUTHORITY\NetworkService", true)]
    [InlineData(@"CONTOSO\svc-hivebdc$", true)]
    [InlineData(@".\hivebdc", true)]
    public void OnlyAnAccountOtherThanLocalSystemGetsTheKeyRight(string? account, bool grant)
        => Assert.Equal(grant, ConsoleMachine.NeedsKeyGrant(account));

    [Fact]
    public void ALocalServiceAccountIsNamedWithTheMachine()
    {
        Assert.Equal(@"SRV01\hivebdc", ConsoleMachine.AccountName(@".\hivebdc", "SRV01"));
        Assert.Equal(@"CONTOSO\svc$", ConsoleMachine.AccountName(@"CONTOSO\svc$", "SRV01"));
    }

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
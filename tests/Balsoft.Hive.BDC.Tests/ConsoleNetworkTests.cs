using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Balsoft.Hive.BDC.Hosting;
using Balsoft.Hive.BDC.P2Plus;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>The Windows console on the network (design 2026-12-08-console-on-the-network.md).</summary>
public sealed class ConsoleNetworkTests : IDisposable
{
    private const string Address = "https://sdo.example.test:5090";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hivebdc-network-" + Guid.NewGuid());
    private readonly X509Certificate2 _cert = SelfSigned("sdo.example.test");
    private readonly SignInOptions _signIn = new() { TenantId = "11111111-2222-3333-4444-555555555555", ClientId = "66666666-7777-8888-9999-000000000000" };

    public ConsoleNetworkTests() => Directory.CreateDirectory(Path.Combine(_dir, "console", "invoices"));

    public void Dispose()
    {
        _cert.Dispose();
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private X509Certificate2? Find(string thumbprint) => thumbprint.Equals(_cert.Thumbprint, StringComparison.OrdinalIgnoreCase) ? _cert : null;

    [Fact]
    public void WithoutAnAddressTheConsoleStaysOnThisMachine()
    {
        Assert.Null(ConsoleNetwork.From("", "", 5090, true, Find, out var problem));
        Assert.Null(problem);
    }

    [Theory]
    [InlineData("http://sdo.example.test:5090", "https")]
    [InlineData("sdo.example.test", "https")]
    [InlineData("https://sdo.example.test:5091", "port")]
    public void AnAddressThatIsNotHttpsOnTheConsolePortIsRefused(string address, string word)
    {
        Assert.Null(ConsoleNetwork.From(address, _cert.Thumbprint, 5090, true, Find, out var problem));
        Assert.Contains(word, problem, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TheNetworkNeedsEntraSignIn()
    {
        Assert.Null(ConsoleNetwork.From(Address, _cert.Thumbprint, 5090, false, Find, out var problem));
        Assert.Contains("sign-in", problem, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AnUnknownCertificateIsRefused()
    {
        Assert.Null(ConsoleNetwork.From(Address, "00FF", 5090, true, Find, out var problem));
        Assert.Contains("00FF", problem);
        using var publicOnly = X509CertificateLoader.LoadCertificate(_cert.Export(X509ContentType.Cert));
        Assert.Null(ConsoleNetwork.From(Address, publicOnly.Thumbprint, 5090, true, _ => publicOnly, out problem));
        Assert.Contains("private key", problem);
    }

    [Fact]
    public void AnHttpsAddressWithSignInAndCertificateOpensTheNetwork()
    {
        var network = ConsoleNetwork.From(Address, _cert.Thumbprint, 5090, true, Find, out var problem);
        Assert.Null(problem);
        Assert.Equal("sdo.example.test", network!.Host);
    }

    [Fact]
    public async Task OnTheNetworkACallerFromAnotherAddressIsServedUnderTheRightNameOnly()
    {
        using var host = Host(Network());
        var ok = await Serve(host, "/signin?return=%2Finvoices%2F", "sdo.example.test:5090", IPAddress.Parse("10.0.0.7"));
        Assert.Equal(302, ok.Status);
        Assert.Contains("redirect_uri=" + Uri.EscapeDataString("https://sdo.example.test:5090/signin"), ok.Location);
        Assert.Contains("secure", ok.SetCookie, StringComparison.OrdinalIgnoreCase);
        var other = await Serve(host, "/invoices/?id=1", "10.0.0.2:5090", IPAddress.Parse("10.0.0.7"));
        Assert.Equal(302, other.Status);
        Assert.Equal("https://sdo.example.test:5090/invoices/?id=1", other.Location);
        var write = await Serve(host, "/signout", "10.0.0.2:5090", IPAddress.Parse("10.0.0.7"), method: "POST");
        Assert.Equal(403, write.Status);
    }

    [Theory]
    [InlineData("sdo.example.test")]
    [InlineData("sdo.example.test:443")]
    public async Task OnPort443TheSignInStartsWithAndWithoutThePortInTheHost(string hostHeader)
    {
        using var host = Host(StandardPort());
        var r = await Serve(host, "/signin?return=%2Finvoices%2F", hostHeader, IPAddress.Parse("10.0.0.7"), localPort: 443);
        Assert.Equal(302, r.Status);
        Assert.StartsWith("https://login.microsoftonline.com/", r.Location);
        Assert.Contains("redirect_uri=" + Uri.EscapeDataString("https://sdo.example.test/signin") + "&", r.Location + "&");
    }

    [Theory]
    [InlineData("10.0.0.2")]
    [InlineData("sdo")]
    public async Task OnPort443AnotherNameGoesToTheAddressWithoutThePort(string hostHeader)
    {
        using var host = Host(StandardPort());
        var page = await Serve(host, "/invoices/?id=1", hostHeader, IPAddress.Parse("10.0.0.7"), localPort: 443);
        Assert.Equal(302, page.Status);
        Assert.Equal("https://sdo.example.test/invoices/?id=1", page.Location);
        var write = await Serve(host, "/signout", hostHeader, IPAddress.Parse("10.0.0.7"), method: "POST", localPort: 443);
        Assert.Equal(403, write.Status);
    }

    [Theory]
    [InlineData("sdo.example.test", "https://sdo.example.test", false)]
    [InlineData("sdo.example.test:443", "https://sdo.example.test", false)]
    [InlineData("sdo.example.test", "http://sdo.example.test", true)]
    [InlineData("sdo.example.test", "https://evil.example", true)]
    public async Task OnPort443AWriteMustComeFromTheHttpsAddress(string hostHeader, string origin, bool refused)
    {
        using var host = Host(StandardPort());
        var r = await Serve(host, "/signout", hostHeader, IPAddress.Parse("10.0.0.7"), method: "POST", origin: origin, localPort: 443);
        Assert.Equal(refused, r.Status == 403);
    }

    [Theory]
    [InlineData(5090, "https://sdo.example.test:5090", 5090)]
    [InlineData(443, "", 443)]
    [InlineData(null, "https://sdo.example.test:5091", 5091)]
    [InlineData(null, "https://sdo.example.test", 443)]
    [InlineData(null, "", 5090)]
    [InlineData(null, null, 5090)]
    [InlineData(null, "sdo.example.test", 5090)]
    public void AnUpdateNeverMovesAConsoleToAnotherPort(int? saved, string? address, int expected)
        => Assert.Equal(expected, ConsoleWebHost.PortFor(saved, address));

    [Fact]
    public async Task OnAnotherPortAHostWithoutThePortIsStillNotKnown()
    {
        using var host = Host(Network());
        var page = await Serve(host, "/signin", "sdo.example.test", IPAddress.Parse("10.0.0.7"));
        Assert.Equal("https://sdo.example.test:5090/signin", page.Location);
        var write = await Serve(host, "/signout", "sdo.example.test", IPAddress.Parse("10.0.0.7"), method: "POST");
        Assert.Equal(403, write.Status);
    }

    [Fact]
    public async Task WithoutTheNetworkAnotherAddressIsStillRefused()
    {
        using var host = Host(null);
        var r = await Serve(host, "/signin", "127.0.0.1:5090", IPAddress.Parse("10.0.0.7"), https: false);
        Assert.Equal(403, r.Status);
    }

    [Fact]
    public async Task AWriteMustComeFromTheHttpsAddress()
    {
        using var host = Host(Network());
        var plain = await Serve(host, "/signout", "sdo.example.test:5090", IPAddress.Parse("10.0.0.7"), method: "POST", origin: "http://sdo.example.test:5090");
        Assert.Equal(403, plain.Status);
        var same = await Serve(host, "/signout", "sdo.example.test:5090", IPAddress.Parse("10.0.0.7"), method: "POST", origin: "https://sdo.example.test:5090");
        Assert.NotEqual(403, same.Status);
    }

    [Fact]
    public async Task TheConsoleAnswersOverHttpsWithASelfSignedCertificate()
    {
        File.WriteAllText(Path.Combine(_dir, "console", "index.html"), "<!DOCTYPE html><title>Hive BDC</title>");
        int free;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0)) { probe.Start(); free = ((IPEndPoint)probe.LocalEndpoint).Port; }
        var network = ConsoleNetwork.From($"https://sdo.example.test:{free}", _cert.Thumbprint, free, true, Find, out _)!;
        using var host = Host(network, free);
        await host.StartAsync(CancellationToken.None);
        int port = await host.Started;
        string? presented = null;
        // /signin answers with a redirect to Microsoft; followed, the callback would see Microsoft's certificate.
        using var handler = new HttpClientHandler { AllowAutoRedirect = false, ServerCertificateCustomValidationCallback = (_, c, _, _) => { presented = c?.Thumbprint; return true; } };
        using var client = new HttpClient(handler);
        var request = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{port}/signin");
        request.Headers.Host = $"sdo.example.test:{port}";
        var response = await client.SendAsync(request);
        Assert.NotNull(presented);
        Assert.Equal(_cert.Thumbprint, presented);
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.StartsWith("https://login.microsoftonline.com/", response.Headers.Location!.ToString());
        await host.StopAsync(CancellationToken.None);
    }

    private ConsoleNetwork Network() => ConsoleNetwork.From(Address, _cert.Thumbprint, 5090, true, Find, out _)!;

    private ConsoleNetwork StandardPort() => ConsoleNetwork.From("https://sdo.example.test:443", _cert.Thumbprint, 443, true, Find, out _)!;

    private ConsoleWebHost Host(ConsoleNetwork? network, int port = 0)
    {
        var api = new EditorApi(new EditorSignInTests.NoSource(), new DraftStore(Path.Combine(_dir, "d.db")), () => true, new P2PlusOptions());
        return new ConsoleWebHost(api, new ConsoleSite(Path.Combine(_dir, "console")), NullLogger.Instance, "9.9.9", port,
            new EditorSignIn(_signIn, new HttpClient()), network: network);
    }

    private static async Task<(int Status, string? Location, string SetCookie)> Serve(ConsoleWebHost host, string pathAndQuery, string hostHeader,
        IPAddress remote, bool https = true, string method = "GET", string? origin = null, int localPort = 5090)
    {
        var http = new DefaultHttpContext();
        int q = pathAndQuery.IndexOf('?');
        http.Request.Method = method;
        http.Request.Scheme = https ? "https" : "http";
        http.Request.IsHttps = https;
        http.Request.Path = q < 0 ? pathAndQuery : pathAndQuery[..q];
        if (q >= 0) http.Request.QueryString = new QueryString(pathAndQuery[q..]);
        http.Request.Host = HostString.FromUriComponent(hostHeader);
        if (origin is not null) http.Request.Headers.Origin = origin;
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(""));
        http.Connection.RemoteIpAddress = remote;
        http.Connection.LocalPort = localPort;
        http.Response.Body = new MemoryStream();
        await host.Serve(http, CancellationToken.None);
        return (http.Response.StatusCode, http.Response.Headers.Location, http.Response.Headers.SetCookie.ToString());
    }

    private static X509Certificate2 SelfSigned(string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(name);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }
}
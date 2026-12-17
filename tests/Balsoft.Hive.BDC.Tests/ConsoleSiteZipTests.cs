using System.IO.Compression;
using System.Text;
using Balsoft.Hive.BDC.Hosting;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>
/// The Windows Setup ships the web console as console.zip next to the service (design 2026-12-17-dashboard-sets-everything-on-prem.md
/// part D, cases 15 and 16): the zip wins over a folder, an entry that names a place outside the console is not served, and
/// a damaged zip leaves the console without pages and says why instead of stopping the service.
/// </summary>
public sealed class ConsoleSiteZipTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hivebdc-consolezip-" + Guid.NewGuid());

    private string Root => Path.Combine(_dir, "console");

    public ConsoleSiteZipTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private void Zip(params (string Name, string Text)[] entries)
    {
        using var archive = ZipFile.Open(Root + ".zip", ZipArchiveMode.Create);
        foreach (var (name, text) in entries)
        {
            using var stream = archive.CreateEntry(name).Open();
            stream.Write(Encoding.UTF8.GetBytes(text));
        }
    }

    [Fact]
    public void TheZipIsServedWithItsPagesAndPolicies()
    {
        Zip(("index.html", "<title>Overview</title>"), ("history/index.html", "<title>History</title>"), ("_next/static/app.js", "x"),
            ("csp.json", """{ "index.html": ["'sha256-AAAA'"] }"""));

        var site = new ConsoleSite(Root);

        Assert.True(site.Available);
        Assert.True(site.TryResolve("/history/", out string history));
        Assert.Equal("<title>History</title>", site.Text(history));
        Assert.Contains("'sha256-AAAA'", site.PolicyFor("index.html"));
        Assert.Equal("", site.Problem);
    }

    [Fact]
    public void TheZipOfTheSetupWinsOverAFolderCopiedByHand()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, "index.html"), "<title>old</title>");
        File.WriteAllText(Path.Combine(Root, "old.html"), "old");
        Zip(("index.html", "<title>new</title>"));

        var site = new ConsoleSite(Root);

        Assert.Equal("<title>new</title>", site.Text("index.html"));
        Assert.DoesNotContain("old.html", site.Names);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("pages/../../outside.txt")]
    [InlineData("/rooted.txt")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("./index.txt")]
    [InlineData("pages//double.txt")]
    public void AnEntryThatNamesAPlaceOutsideTheConsoleIsNotServed(string name)
    {
        Zip(("index.html", "<title>Overview</title>"), (name, "secret"));

        var site = new ConsoleSite(Root);

        Assert.Equal(["index.html"], site.Names);
        Assert.True(site.Available);
    }

    [Fact]
    public void ABackslashEntryIsReadAsAFolder()
    {
        Zip(("index.html", "x"), (@"history\index.html", "<title>History</title>"));

        var site = new ConsoleSite(Root);

        Assert.True(site.TryResolve("/history/", out string name));
        Assert.Equal("history/index.html", name);
    }

    [Fact]
    public void ADamagedZipLeavesTheConsoleWithoutPagesAndSaysWhy()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, "index.html"), "<title>old</title>");
        File.WriteAllBytes(Root + ".zip", [0x50, 0x4B, 0x03, 0x04, 1, 2, 3]);

        var site = new ConsoleSite(Root);

        Assert.False(site.Available);
        Assert.Empty(site.Names);
        Assert.Contains("console.zip cannot be read", site.Problem);
    }

    [Fact]
    public void WithoutAZipTheFolderIsUsedAsBefore()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, "index.html"), "<title>Overview</title>");

        var site = new ConsoleSite(Root + Path.DirectorySeparatorChar);

        Assert.True(site.Available);
        Assert.Equal("", site.Problem);
    }
}
using System.Text.Json;
using Balsoft.Hive.BDC.Hosting;
using Balsoft.Hive.BDC.Storage;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>The console settings of each user (design 2026-12-06-user-settings.md, failure cases 1, 2, 4 and 5).</summary>
public sealed class UserSettingsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hivebdc-usersettings-" + Guid.NewGuid());

    public UserSettingsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    [Theory] // case 1
    [InlineData("""{"language":"fr"}""", "settingsLanguage")]
    [InlineData("""{"timeZone":"Mars/Olympus"}""", "settingsTimeZone")]
    [InlineData("""{"timeZone":"W. Europe Standard Time"}""", "settingsTimeZone")]
    [InlineData("""{"timeZone":"+01:00"}""", "settingsTimeZone")]
    [InlineData("""{"format":"us"}""", "settingsFormat")]
    [InlineData("""{"theme":"blue"}""", "settingsTheme")]
    [InlineData("""{"startPage":"https://evil.example/"}""", "settingsStartPage")]
    [InlineData("""{"startPage":"/setup/"}""", "settingsStartPage")]
    [InlineData("not json", "settingsBody")]
    public void AValueThatIsNotAllowedIsRefusedWithItsCode(string body, string code)
    {
        var (settings, refused, _) = UserSettings.Parse(body);
        Assert.Null(settings);
        Assert.Equal(code, refused);
    }

    [Fact]
    public void AllowedValuesAreKeptAndBlanksMeanTheDefault()
    {
        var (settings, code, _) = UserSettings.Parse(
            """{"language":"de","timeZone":"America/New_York","format":"iso","theme":"dark","startPage":"/invoices/","startCompany":" MB ","user":"someone-else"}""");
        Assert.Null(code);
        Assert.Equal(new UserSettings("de", "America/New_York", "iso", "dark", "/invoices/", "MB"), settings);
        Assert.Equal(new UserSettings(), UserSettings.Parse("""{"language":" ","format":""}""").Settings);
    }

    public static IEnumerable<object[]> Stores()
    {
        yield return ["sqlite"];
        yield return ["table"];
    }

    private IUserSettingsStore Store(string kind, List<string>? warnings = null)
        => kind == "sqlite"
            ? new SqliteUserSettingsStore(Path.Combine(_dir, "user-settings.db"), w => warnings?.Add(w))
            : new TableUserSettingsStore(_rows, "t", w => warnings?.Add(w));

    private readonly MemoryTableRows _rows = new();

    [Theory] // cases 2 and 5
    [MemberData(nameof(Stores))]
    public void EachUserHasTheirOwnRecordAndTheLastSaveWins(string kind)
    {
        var store = Store(kind);
        Assert.Null(store.Get("entra:t:anna"));
        store.Put("entra:t:anna", new UserSettings("de", "Europe/Berlin", "de", "dark"));
        store.Put("entra:t:ben", new UserSettings("en", "America/New_York"));
        store.Put("entra:t:anna", new UserSettings(Format: "iso"));
        Assert.Equal(new UserSettings(Format: "iso"), store.Get("entra:t:anna"));
        Assert.Equal("America/New_York", store.Get("entra:t:ben")!.TimeZone);
        Assert.Equal(new UserSettings(Format: "iso"), Store(kind).Get("entra:t:anna"));
    }

    [Fact] // case 4
    public void ABrokenRowGivesTheDefaultsAndAWarning()
    {
        var warnings = new List<string>();
        var store = Store("sqlite", warnings);
        store.Put("entra:t:anna", new UserSettings("de"));
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(_dir, "user-settings.db")};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE user_settings SET body = '{broken'";
            cmd.ExecuteNonQuery();
        }
        Assert.Null(store.Get("entra:t:anna"));
        Assert.Contains(warnings, w => w.Contains("broken"));
    }

    [Fact] // case 4
    public void StorageThatIsDownGivesTheDefaults()
    {
        var warnings = new List<string>();
        var store = new TableUserSettingsStore(new DownRows(), "t", warnings.Add);
        Assert.Null(store.Get("entra:t:anna"));
        Assert.Single(warnings);
    }

    [Fact]
    public void TheStoredRecordLeavesOutUnsetValues()
        => Assert.Equal("""{"language":"de"}""", JsonSerializer.Serialize(new UserSettings("de"), UserSettings.Json));

    private sealed class DownRows : ITableRows
    {
        public void Ensure(string table) => throw new HttpRequestException("down");
        public StateRow? Get(string table, string partition, string row) => throw new HttpRequestException("down");
        public IEnumerable<StateRow> Query(string table, RowQuery query) => throw new HttpRequestException("down");
        public void Upsert(string table, StateRow row, bool merge = false) => throw new HttpRequestException("down");
        public bool TryAdd(string table, StateRow row) => throw new HttpRequestException("down");
        public bool TryReplace(string table, StateRow row) => throw new HttpRequestException("down");
        public void Delete(string table, string partition, string row) => throw new HttpRequestException("down");
    }
}

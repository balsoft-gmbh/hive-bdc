using System.Security.Authentication;
using Balsoft.Hive.BDC.Configuration;
using Balsoft.Hive.BDC.Connectors;
using Balsoft.Hive.BDC.Storage;
using Microsoft.Data.SqlClient;

namespace Balsoft.Hive.BDC.P2Plus;

/// <summary>What the database check found; <see cref="Code"/> names the result for the wizard's text.</summary>
public sealed record DatabaseCheck(bool Ok, string Code, int Invoices, bool CanWrite, bool Certificate);

/// <summary>
/// The invoice database as a named connection of kind <see cref="ConnectionKinds.SqlServer"/>, set up in the wizard:
/// encrypted, read-only, the password kept protected like every other connection secret.
/// </summary>
public static class DatabaseConnection
{
    /// <summary>The name the wizard gives the connection and writes to HiveBDC:P2Plus:Connection.</summary>
    public const string Id = "p2plus-database";

    public static string ConnectionString(ConnectionOptions connection, Func<string, string>? unprotect = null)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = connection.Setting("Server"),
            InitialCatalog = connection.Setting("Database"),
            UserID = connection.Setting("UserName"),
            Password = (unprotect ?? SecretProtector.Unprotect)(connection.Secret),
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = TrustsCertificate(connection),
            ApplicationIntent = ApplicationIntent.ReadOnly,
            ConnectTimeout = 10,
        };
        return builder.ConnectionString;
    }

    public static bool TrustsCertificate(ConnectionOptions connection)
        => bool.TryParse(connection.Setting("TrustServerCertificate"), out bool trust) && trust;

    /// <summary>The connection string of the database connection with this name, or null when there is none.</summary>
    public static string? Find(IEnumerable<ConnectionOptions> connections, string? id, Func<string, string>? unprotect = null)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var connection = connections.FirstOrDefault(c => c.Kind == ConnectionKinds.SqlServer && string.Equals(c.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
        return connection is null ? null : ConnectionString(connection, unprotect);
    }

    /// <summary>Opens the database, counts the invoices and asks whether the login could write them; never writes.</summary>
    public static async Task<DatabaseCheck> ProbeAsync(string connectionString, CancellationToken ct)
    {
        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 30;
            command.CommandText = "SELECT COUNT(*) FROM RECHNUNG";
            int invoices = Convert.ToInt32(await command.ExecuteScalarAsync(ct));
            command.CommandText = "SELECT ISNULL(HAS_PERMS_BY_NAME('RECHNUNG', 'OBJECT', 'INSERT'), 0)";
            bool canWrite = Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == 1;
            return new DatabaseCheck(true, "dbOk", invoices, canWrite, false);
        }
        catch (SqlException ex) when (ex.Number == 18456) { return new DatabaseCheck(false, "dbLogin", 0, false, false); }
        catch (SqlException ex) when (ex.Number == 208) { return new DatabaseCheck(false, "dbNoInvoices", 0, false, false); }
        catch (SqlException ex) when (IsCertificate(ex)) { return new DatabaseCheck(false, "dbCertificate", 0, false, true); }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or ArgumentException)
        {
            return new DatabaseCheck(false, "dbUnreachable", 0, false, false);
        }
    }

    private static bool IsCertificate(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
            if (e is AuthenticationException || e.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}

/// <summary>The invoice database on the Connections page: the same settings and check as the set-up step.</summary>
public sealed class SqlServerConnectionKind(Func<string, CancellationToken, Task<DatabaseCheck>>? probe = null) : IConnectionKind
{
    public ConnectionDescriptor Descriptor { get; } = new(
        ConnectionKinds.SqlServer, "Invoice database (SQL Server)", "Read invoices from SQL Server with a read-only login (the P2Plus connector).",
        new[]
        {
            new SourceSetting("Server", "Server", SourceSteps.Which, Hint: @"Name or address, with the instance or port if needed: sql01\P2PLUS or sql01,1433."),
            new SourceSetting("Database", "Database", SourceSteps.Which),
            new SourceSetting("UserName", "SQL login", SourceSteps.Which),
            new SourceSetting("TrustServerCertificate", "Trust the server certificate", SourceSteps.Which, Required: false,
                Hint: "true only when SQL Server uses its own certificate; the connection stays encrypted. Default false."),
        },
        "Password", "Stored encrypted on this machine and never shown again.");

    private static readonly Dictionary<string, string> Texts = new()
    {
        ["dbLogin"] = "SQL Server refused the login. Check the user and the password.",
        ["dbNoInvoices"] = "Connected, but the database has no table RECHNUNG. Check the database name.",
        ["dbCertificate"] = "SQL Server refused the encrypted connection because its certificate is not trusted. Ask IT for a trusted certificate, or set Trust the server certificate to true.",
        ["dbUnreachable"] = "The server did not answer. Check the server name, the port and the firewall.",
    };

    public async Task<string> TestAsync(ConnectionOptions connection)
    {
        var result = await (probe ?? DatabaseConnection.ProbeAsync)(DatabaseConnection.ConnectionString(connection), CancellationToken.None);
        if (!result.Ok) throw new ConnectorException(Texts.GetValueOrDefault(result.Code, Texts["dbUnreachable"]), retryLater: false);
        string said = $"Connected. The database has {result.Invoices} invoices.";
        return result.CanWrite ? said + " This login may change the invoices; a read-only login is safer." : said;
    }
}

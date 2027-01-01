using Microsoft.Data.Sqlite;

namespace ResearchPlatform.Infrastructure.Persistence;

/// <summary>
/// Opens SQLite connections with <c>PRAGMA busy_timeout = 10000;</c>,
/// <c>PRAGMA foreign_keys = ON;</c>, and <c>PRAGMA recursive_triggers = ON;</c>
/// consistently enforced so append-only triggers fire even on <c>INSERT OR REPLACE</c>
/// conflict resolution. For file-backed databases, enables <c>WAL</c> journal mode so
/// concurrent MCP reads and scheduled daily writes do not block or corrupt each other.
/// </summary>
public sealed class SqliteConnectionFactory
{
    private const string ConnectionPragmasSql = """
        PRAGMA busy_timeout = 10000;
        PRAGMA foreign_keys = ON;
        PRAGMA recursive_triggers = ON;
        """;

    private const string WalPragmasSql = """
        PRAGMA journal_mode = WAL;
        PRAGMA synchronous = NORMAL;
        """;

    private readonly bool _enableWal;

    public string ConnectionString { get; }

    public SqliteConnectionFactory(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException("SQLite connection string cannot be null, empty, or whitespace.", nameof(connectionString));
        }

        ConnectionString = connectionString;
        var builder = new SqliteConnectionStringBuilder(connectionString);
        var dataSource = (builder.DataSource ?? string.Empty).Trim();
        _enableWal = builder.Mode != SqliteOpenMode.Memory
            && !string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(dataSource);
    }

    public SqliteConnection CreateOpenConnection()
    {
        var connection = new SqliteConnection(ConnectionString);
        try
        {
            connection.Open();
            using var pragmaCommand = connection.CreateCommand();
            pragmaCommand.CommandText = ConnectionPragmasSql;
            pragmaCommand.ExecuteNonQuery();
            if (_enableWal)
            {
                using var walCommand = connection.CreateCommand();
                walCommand.CommandText = WalPragmasSql;
                walCommand.ExecuteNonQuery();
            }

            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public async Task<SqliteConnection> CreateOpenConnectionAsync(CancellationToken ct = default)
    {
        var connection = new SqliteConnection(ConnectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var pragmaCommand = connection.CreateCommand();
            pragmaCommand.CommandText = ConnectionPragmasSql;
            await pragmaCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            if (_enableWal)
            {
                await using var walCommand = connection.CreateCommand();
                walCommand.CommandText = WalPragmasSql;
                await walCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

using System.Data;
using System.Globalization;
using System.Net.Sockets;
using AIDashboards.Core;
using Npgsql;
using NpgsqlTypes;

namespace AIDashboards.Db.Postgres;

/// <summary><paramref name="timeZone"/> decides which day a moment with a time zone belongs to.</summary>
public sealed class PostgresProvider(ServerSettings settings, string timeZone = "") : IServerProvider
{
    private const int CatalogTimeoutSeconds = 10;

    private readonly TimeZoneInfo _zone = timeZone.Length == 0 ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(timeZone);

    public ISqlDialect Dialect { get; } = new PostgresDialect();

    private string ConnectionString() => new NpgsqlConnectionStringBuilder
    {
        Host = settings.Server,
        Port = settings.Port ?? 5432,
        Database = settings.Database,
        Username = settings.User,
        Password = settings.Password,
        SslMode = settings.TrustServerCertificate ? SslMode.Require : settings.IsLocal ? SslMode.Prefer : SslMode.VerifyFull,
        Timeout = 10,
        ApplicationName = "AI Dashboards",
    }.ConnectionString;

    internal async Task<NpgsqlConnection> OpenAsync(CancellationToken cancel)
    {
        var connection = new NpgsqlConnection(ConnectionString());
        try
        {
            await connection.OpenAsync(cancel);
            // PostgreSQL knows zones by their IANA names; Windows has its own.
            var zone = TimeZoneInfo.TryConvertWindowsIdToIanaId(_zone.Id, out var iana) ? iana : _zone.Id;
            await using var session = connection.CreateCommand();
            // The read-only setting is a second net. Give up quickly rather than wait on a lock.
            session.CommandText = "SELECT set_config('default_transaction_read_only', 'on', false), " +
                                  "set_config('lock_timeout', '2s', false), set_config('TimeZone', $1, false)";
            session.Parameters.Add(new NpgsqlParameter { Value = zone });
            await session.ExecuteNonQueryAsync(cancel);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async Task<RawRows> ExecuteAsync(GuardedQuery query, TimeSpan timeout, CancellationToken cancel = default)
    {
        await using var connection = await OpenAsync(cancel);
        await using (var limit = connection.CreateCommand())
        {
            limit.CommandText = $"SET statement_timeout = {(int)timeout.TotalMilliseconds}";
            await limit.ExecuteNonQueryAsync(cancel);
        }

        await using var command = connection.CreateCommand();
        command.CommandText = query.Query.Text;
        command.CommandTimeout = (int)timeout.TotalSeconds + 5;
        // Positional: $1 is the first. The names are $1, $2 and so on.
        foreach (var (_, value) in query.Query.Parameters.OrderBy(p => int.Parse(p.Key[1..], CultureInfo.InvariantCulture)))
            command.Parameters.Add(Parameter(value));

        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancel);
            var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
            var rows = new List<object?[]>();
            while (await reader.ReadAsync(cancel))
            {
                var row = new object?[reader.FieldCount];
                for (var i = 0; i < row.Length; i++) row[i] = await reader.IsDBNullAsync(i, cancel) ? null : Plain(reader.GetValue(i));
                rows.Add(row);
            }
            return new RawRows(columns, rows);
        }
        catch (PostgresException error) when (error.SqlState is PostgresErrorCodes.QueryCanceled or PostgresErrorCodes.LockNotAvailable)
        {
            throw new TimeoutException("This took too long and was stopped.");
        }
        catch (NpgsqlException error) when (error.InnerException is TimeoutException)
        {
            throw new TimeoutException("This took too long and was stopped.");
        }
    }

    private static NpgsqlParameter Parameter(object value) => value switch
    {
        DateOnly date => new NpgsqlParameter { Value = date, NpgsqlDbType = NpgsqlDbType.Date },
        // Left untyped, so the server matches it to the column: text, char(n) or an enum.
        string text => new NpgsqlParameter { Value = text, NpgsqlDbType = NpgsqlDbType.Unknown },
        _ => new NpgsqlParameter { Value = value },
    };

    private object Plain(object value) => value switch
    {
        short number => (long)number,
        int number => (long)number,
        float number => (double)number,
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime { Kind: DateTimeKind.Utc } moment => Text(TimeZoneInfo.ConvertTimeFromUtc(moment, _zone)),
        DateTime date => Text(date),
        _ => value,
    };

    private static string Text(DateTime date) => date.ToString(
        date.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    // Tables, views and foreign tables this login can read. Parts of a partitioned table are read through their parent.
    private const string Readable = """
        c.relkind IN ('r', 'p', 'v', 'm', 'f') AND NOT c.relispartition
        AND n.nspname <> 'information_schema' AND n.nspname NOT LIKE 'pg\_%'
        AND has_schema_privilege(n.oid, 'USAGE') AND has_any_column_privilege(c.oid, 'SELECT')
        """;

    private const string Columns = $"""
        SELECT n.nspname::text, c.relname::text, a.attname::text, b.typname::text, b.typtype::text,
               CASE WHEN a.atttypmod > 4 THEN a.atttypmod - 4 ELSE -1 END,
               EXISTS (SELECT 1 FROM pg_index i WHERE i.indrelid = c.oid AND i.indisprimary AND a.attnum = ANY (i.indkey)),
               EXISTS (SELECT 1 FROM pg_index i WHERE i.indrelid = c.oid AND i.indisunique AND i.indisvalid
                       AND i.indpred IS NULL AND i.indnkeyatts = 1 AND i.indkey[0] = a.attnum),
               CASE WHEN c.relkind = 'r' AND c.reltuples >= 0 THEN c.reltuples::bigint END
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
        JOIN pg_type t ON t.oid = a.atttypid
        JOIN pg_type b ON b.oid = CASE WHEN t.typtype = 'd' THEN t.typbasetype ELSE t.oid END
        WHERE {Readable}
        ORDER BY n.nspname, c.relname, a.attnum
        """;

    private const string Keys = $"""
        SELECT n.nspname::text, c.relname::text, a.attname::text, rn.nspname::text, r.relname::text, ra.attname::text
        FROM pg_constraint f
        JOIN pg_class c ON c.oid = f.conrelid
        JOIN pg_namespace n ON n.oid = c.relnamespace
        JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum = f.conkey[1]
        JOIN pg_class r ON r.oid = f.confrelid
        JOIN pg_namespace rn ON rn.oid = r.relnamespace
        JOIN pg_attribute ra ON ra.attrelid = r.oid AND ra.attnum = f.confkey[1]
        WHERE f.contype = 'f' AND array_length(f.conkey, 1) = 1 AND {Readable}
        """;

    private sealed record Found(string Schema, string Table, string Name, string Type, bool IsEnum, int Length,
        bool IsKey, bool IsUnique, long? Rows);

    private static async Task<List<Found>> ReadColumnsAsync(NpgsqlConnection connection, CancellationToken cancel)
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = CatalogTimeoutSeconds;
        command.CommandText = Columns;
        var found = new List<Found>();
        await using var reader = await command.ExecuteReaderAsync(cancel);
        while (await reader.ReadAsync(cancel))
            found.Add(new Found(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4) == "e", reader.GetInt32(5), reader.GetBoolean(6), reader.GetBoolean(7),
                reader.IsDBNull(8) ? null : reader.GetInt64(8)));
        return found;
    }

    public async Task<SchemaCatalog> ReadCatalogAsync(CancellationToken cancel = default)
    {
        await using var connection = await OpenAsync(cancel);
        var columns = await ReadColumnsAsync(connection, cancel);
        return new SchemaCatalog(columns.GroupBy(c => (c.Schema, c.Table))
            .Select(t => new TableInfo(FullName(t.Key.Schema, t.Key.Table),
                t.Select(c => new ColumnInfo(c.Name, Kind(TypeName(c)), c.IsUnique)).ToList(), t.Key.Schema, t.Key.Table))
            .ToList());
    }

    public async Task<DatabaseStructure> ReadStructureAsync(CancellationToken cancel = default)
    {
        await using var connection = await OpenAsync(cancel);
        var columns = await ReadColumnsAsync(connection, cancel);

        var keys = new List<ForeignKey>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandTimeout = CatalogTimeoutSeconds;
            command.CommandText = Keys;
            await using var reader = await command.ExecuteReaderAsync(cancel);
            while (await reader.ReadAsync(cancel))
                keys.Add(new ForeignKey(FullName(reader.GetString(0), reader.GetString(1)), reader.GetString(2),
                    FullName(reader.GetString(3), reader.GetString(4)), reader.GetString(5)));
        }

        var tables = columns.GroupBy(c => (c.Schema, c.Table))
            .Select(t => new TableDetail(FullName(t.Key.Schema, t.Key.Table), t.Key.Schema, t.Key.Table,
                t.Select(c => new ColumnDetail(c.Name, TypeName(c), Kind(TypeName(c)),
                    // An enum is a short list of codes, whatever its declared size.
                    c.IsEnum ? 30 : c.Length, c.IsKey)).ToList(),
                t.First().Rows))
            .ToList();
        return new DatabaseStructure(tables, keys);
    }

    private static string FullName(string schema, string table) => schema == "public" ? table : $"{schema}.{table}";

    /// <summary>The names the other providers use, so analysis and the AI see one vocabulary.</summary>
    private static string TypeName(Found column) => column.IsEnum ? "varchar" : column.Type switch
    {
        "int2" => "smallint",
        "int4" => "int",
        "int8" => "bigint",
        "numeric" => "decimal",
        "float4" => "real",
        "float8" => "float",
        "bpchar" => "char",
        "citext" or "name" => "varchar",
        "timestamp" => "datetime2",
        "timestamptz" => "datetimeoffset",
        "bool" => "bit",
        var other => other,
    };

    private static ColumnKind Kind(string type) => type switch
    {
        "smallint" or "int" or "bigint" or "decimal" or "money" or "float" or "real" => ColumnKind.Number,
        "char" or "varchar" or "text" => ColumnKind.Text,
        "date" or "datetime2" or "datetimeoffset" => ColumnKind.Date,
        "bit" => ColumnKind.Bool,
        _ => ColumnKind.Other,
    };

    // Every role the login belongs to counts, because it can switch to any of them.
    private const string WriteCheck = """
        WITH roles AS (
            SELECT oid, rolname, rolsuper, rolcreatedb, rolcreaterole, rolreplication, rolbypassrls
            FROM pg_roles WHERE pg_has_role(session_user, oid, 'MEMBER')
        ), found AS (
            SELECT 0 AS rank, 'It is a server administrator.' AS reason FROM roles WHERE rolsuper
            UNION SELECT 1, 'Server: CREATEDB' FROM roles WHERE rolcreatedb
            UNION SELECT 1, 'Server: CREATEROLE' FROM roles WHERE rolcreaterole
            UNION SELECT 1, 'Server: REPLICATION' FROM roles WHERE rolreplication
            UNION SELECT 1, 'Server: BYPASSRLS' FROM roles WHERE rolbypassrls
            UNION SELECT 1, 'Server: member of ' || rolname FROM roles
                WHERE rolname IN ('pg_write_all_data', 'pg_execute_server_program', 'pg_write_server_files', 'pg_signal_backend')
            UNION SELECT 2, 'Database: CREATE' FROM roles WHERE has_database_privilege(oid, current_database(), 'CREATE')
            UNION SELECT 3, 'Schema ' || n.nspname || ': CREATE' FROM roles r, pg_namespace n
                WHERE n.nspname <> 'information_schema' AND n.nspname NOT LIKE 'pg\_%' AND has_schema_privilege(r.oid, n.oid, 'CREATE')
            UNION SELECT 4, n.nspname || '.' || c.relname || ': ' || p.name
                FROM roles r, pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace,
                     (VALUES ('INSERT'), ('UPDATE'), ('DELETE'), ('TRUNCATE')) AS p(name)
                WHERE c.relkind IN ('r', 'p', 'v', 'm', 'f') AND n.nspname <> 'information_schema' AND n.nspname NOT LIKE 'pg\_%'
                  AND has_table_privilege(r.oid, c.oid, p.name)
            UNION SELECT 4, n.nspname || '.' || c.relname || ': ' || p.name || ' on some columns'
                FROM roles r, pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace, (VALUES ('INSERT'), ('UPDATE')) AS p(name)
                WHERE c.relkind IN ('r', 'p', 'v', 'm', 'f') AND n.nspname <> 'information_schema' AND n.nspname NOT LIKE 'pg\_%'
                  AND has_any_column_privilege(r.oid, c.oid, p.name) AND NOT has_table_privilege(r.oid, c.oid, p.name)
            UNION SELECT 4, n.nspname || '.' || c.relname || ': UPDATE'
                FROM roles r, pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE CASE WHEN c.relkind = 'S' THEN has_sequence_privilege(r.oid, c.oid, 'UPDATE') ELSE false END
        )
        SELECT reason FROM found ORDER BY rank, reason LIMIT 20
        """;

    public async Task<WriteCheckResult> CheckWriteAsync(CancellationToken cancel = default)
    {
        // A failure to connect is the caller's problem; only a failed check is treated as "can write".
        await using var connection = await OpenAsync(cancel);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = WriteCheck;
            command.CommandTimeout = 30;
            var reasons = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(cancel);
            while (await reader.ReadAsync(cancel)) reasons.Add(reader.GetString(0));
            return new WriteCheckResult(reasons);
        }
        catch (NpgsqlException)
        {
            return new WriteCheckResult([WriteCheckResult.Unchecked]);
        }
    }

    /// <summary>A script for a database administrator. The app never runs it.</summary>
    public static string ReaderScript(string database, string login = "aidash_reader")
    {
        var db = Name(string.IsNullOrWhiteSpace(database) ? "yourdb" : database);
        var user = Name(login);
        return $"""
            CREATE ROLE {user} LOGIN PASSWORD '{ReaderScripts.PasswordPlaceholder}'
              NOSUPERUSER NOCREATEDB NOCREATEROLE;
            GRANT CONNECT ON DATABASE {db} TO {user};
            GRANT pg_read_all_data TO {user};
            ALTER ROLE {user} SET default_transaction_read_only = on;
            ALTER ROLE {user} SET statement_timeout = '30s';
            """;

        static string Name(string name) => "\"" + ReaderScripts.OneLine(name).Replace("\"", "\"\"") + "\"";
    }

    /// <summary>A message that is safe to show: driver text can repeat what was typed.</summary>
    public static string Describe(Exception error) => error switch
    {
        PostgresException { SqlState: "28P01" or "28000" } => "The server did not accept that user name and password.",
        PostgresException { SqlState: "3D000" or "42501" } => "The database could not be opened. Check its name and that this login may use it.",
        PostgresException postgres => $"PostgreSQL error {postgres.SqlState}.",
        NpgsqlException { InnerException: SocketException or TimeoutException } =>
            "The server could not be reached. Check its name and that it is running.",
        NpgsqlException npgsql when npgsql.Message.Contains("SSL", StringComparison.Ordinal) ||
                                    npgsql.InnerException is System.Security.Authentication.AuthenticationException =>
            "A secure connection could not be made. If you know this server, tick \"Trust the server certificate\".",
        _ => "Could not connect.",
    };
}

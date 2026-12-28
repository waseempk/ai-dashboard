using System.Globalization;
using System.Text.RegularExpressions;
using AIDashboards.Core;
using MySqlConnector;

namespace AIDashboards.Db.MySql;

/// <summary>MySQL and MariaDB. <paramref name="timeZone"/> decides which day a TIMESTAMP belongs to.</summary>
public sealed partial class MySqlProvider(ServerSettings settings, string timeZone = "") : IServerProvider
{
    private const int CatalogTimeoutSeconds = 10;

    public ISqlDialect Dialect { get; } = new MySqlSqlDialect();

    private string ConnectionString() => new MySqlConnectionStringBuilder
    {
        Server = settings.Server,
        Port = (uint)(settings.Port ?? 3306),
        Database = settings.Database,
        UserID = settings.User ?? "",
        Password = settings.Password ?? "",
        SslMode = settings.TrustServerCertificate ? MySqlSslMode.Required
            : settings.IsLocal ? MySqlSslMode.Preferred : MySqlSslMode.VerifyFull,
        ConnectionTimeout = 10,
        ApplicationName = "AI Dashboards",
        AllowLoadLocalInfile = false,
        ConvertZeroDateTime = true,
    }.ConnectionString;

    internal async Task<MySqlConnection> OpenAsync(CancellationToken cancel)
    {
        var connection = new MySqlConnection(ConnectionString());
        try
        {
            await connection.OpenAsync(cancel);
            var zone = timeZone.Length == 0 ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(timeZone);
            // An offset, because named zones need tables that many servers have not loaded.
            var offset = zone.GetUtcOffset(DateTimeOffset.UtcNow);
            var sign = offset < TimeSpan.Zero ? "-" : "+";
            await using var session = connection.CreateCommand();
            // The read-only setting is a second net. Give up quickly rather than wait on a lock.
            session.CommandText = "SET SESSION TRANSACTION READ ONLY; SET SESSION lock_wait_timeout = 2, " +
                                  $"SESSION innodb_lock_wait_timeout = 2, SESSION time_zone = '{sign}{offset.Duration():hh\\:mm}';";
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
            // The two servers name and count this differently.
            limit.CommandText = connection.ServerVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase)
                ? $"SET SESSION max_statement_time = {(int)timeout.TotalSeconds}"
                : $"SET SESSION max_execution_time = {(int)timeout.TotalMilliseconds}";
            await limit.ExecuteNonQueryAsync(cancel);
        }

        await using var command = connection.CreateCommand();
        command.CommandText = query.Query.Text;
        command.CommandTimeout = (int)timeout.TotalSeconds + 5;
        foreach (var (name, value) in query.Query.Parameters)
            command.Parameters.AddWithValue(name, value is DateOnly date ? date.ToDateTime(TimeOnly.MinValue) : value);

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
        // 3024 is MySQL's time limit, 1969 MariaDB's, 1205 a lock that was not released.
        catch (MySqlException error) when (error.Number is 3024 or 1969 or 1205 ||
                                           error.ErrorCode == MySqlErrorCode.CommandTimeoutExpired)
        {
            throw new TimeoutException("This took too long and was stopped.");
        }
    }

    private static object? Plain(object value) => value switch
    {
        sbyte number => (long)number,
        byte number => (long)number,
        short number => (long)number,
        ushort number => (long)number,
        int number => (long)number,
        uint number => (long)number,
        ulong number => number <= long.MaxValue ? (long)number : (decimal)number,
        float number => (double)number,
        // "0000-00-00" means no date.
        DateTime date => date == DateTime.MinValue ? null : date.ToString(
            date.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        _ => value,
    };

    // Plain queries joined here: correlated subqueries over information_schema are very slow on some servers.
    private const string Tables = """
        SELECT table_name, table_type, table_rows FROM information_schema.tables WHERE table_schema = DATABASE()
        """;

    private const string Columns = """
        SELECT table_name, column_name, LOWER(data_type), LOWER(column_type), character_maximum_length
        FROM information_schema.columns WHERE table_schema = DATABASE()
        ORDER BY table_name, ordinal_position
        """;

    private const string UniqueIndexes = """
        SELECT table_name, index_name, column_name FROM information_schema.statistics
        WHERE table_schema = DATABASE() AND non_unique = 0
        """;

    private const string Keys = """
        SELECT table_name, constraint_name, column_name, referenced_table_name, referenced_column_name
        FROM information_schema.key_column_usage
        WHERE table_schema = DATABASE() AND referenced_table_schema = DATABASE()
        """;

    private sealed record Found(string Table, string Name, string Type, int Length, bool IsKey, bool IsUnique, long? Rows);

    private static async Task<List<object[]>> CatalogAsync(MySqlConnection connection, string sql, CancellationToken cancel)
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = CatalogTimeoutSeconds;
        command.CommandText = sql;
        var rows = new List<object[]>();
        await using var reader = await command.ExecuteReaderAsync(cancel);
        while (await reader.ReadAsync(cancel))
        {
            var row = new object[reader.FieldCount];
            reader.GetValues(row);
            rows.Add(row);
        }
        return rows;
    }

    private static long? Number(object value) => value is DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);

    private static async Task<List<Found>> ReadColumnsAsync(MySqlConnection connection, CancellationToken cancel)
    {
        var tables = (await CatalogAsync(connection, Tables, cancel)).ToDictionary(r => (string)r[0],
            // Unknown rather than zero: the server's estimate can lag far behind the table. Views have none.
            r => (string)r[1] == "BASE TABLE" && Number(r[2]) is { } count && count > 0 ? count : (long?)null,
            StringComparer.Ordinal);
        var indexes = (await CatalogAsync(connection, UniqueIndexes, cancel))
            .GroupBy(r => ((string)r[0], (string)r[1]), r => (string)r[2]).ToList();
        var primary = indexes.Where(i => i.Key.Item2 == "PRIMARY")
            .SelectMany(i => i.Select(column => (i.Key.Item1, column))).ToHashSet();
        var unique = indexes.Where(i => i.Count() == 1).Select(i => (i.Key.Item1, i.First())).ToHashSet();

        return (await CatalogAsync(connection, Columns, cancel)).Select(r =>
        {
            var (table, name, type) = ((string)r[0], (string)r[1], (string)r[2]);
            var length = r[4] is DBNull ? 0 : (int)Math.Min(Convert.ToDecimal(r[4], CultureInfo.InvariantCulture), int.MaxValue);
            // An enum is a short list of codes, whatever its longest name.
            return new Found(table, name, TypeName(type, (string)r[3]), type == "enum" ? 30 : length,
                primary.Contains((table, name)), unique.Contains((table, name)), tables.GetValueOrDefault(table));
        }).ToList();
    }

    public async Task<SchemaCatalog> ReadCatalogAsync(CancellationToken cancel = default)
    {
        await using var connection = await OpenAsync(cancel);
        var columns = await ReadColumnsAsync(connection, cancel);
        return new SchemaCatalog(columns.GroupBy(c => c.Table)
            .Select(t => new TableInfo(t.Key, t.Select(c => new ColumnInfo(c.Name, Kind(c.Type), c.IsUnique)).ToList(),
                ObjectName: t.Key))
            .ToList());
    }

    public async Task<DatabaseStructure> ReadStructureAsync(CancellationToken cancel = default)
    {
        await using var connection = await OpenAsync(cancel);
        var columns = await ReadColumnsAsync(connection, cancel);

        // Only links of one column.
        var keys = (await CatalogAsync(connection, Keys, cancel))
            .GroupBy(r => ((string)r[0], (string)r[1])).Where(g => g.Count() == 1).Select(g => g.First())
            .Select(r => new ForeignKey((string)r[0], (string)r[2], (string)r[3], (string)r[4])).ToList();

        var tables = columns.GroupBy(c => c.Table)
            .Select(t => new TableDetail(t.Key, null, t.Key,
                t.Select(c => new ColumnDetail(c.Name, c.Type, Kind(c.Type), c.Length, c.IsKey)).ToList(), t.First().Rows))
            .ToList();
        return new DatabaseStructure(tables, keys);
    }

    /// <summary>The names the other providers use, so analysis and the AI see one vocabulary.</summary>
    private static string TypeName(string type, string full) => type switch
    {
        "tinyint" when full.StartsWith("tinyint(1)", StringComparison.Ordinal) => "bit",
        "mediumint" or "integer" => "int",
        "double" => "float",
        "float" => "real",
        "enum" => "varchar",
        "tinytext" or "text" or "mediumtext" or "longtext" => "clob",
        "datetime" => "datetime2",
        "timestamp" => "datetimeoffset",
        "bit" when full != "bit(1)" => "bits",
        _ => type,
    };

    private static ColumnKind Kind(string type) => type switch
    {
        "tinyint" or "smallint" or "int" or "bigint" or "decimal" or "float" or "real" => ColumnKind.Number,
        "char" or "varchar" or "clob" => ColumnKind.Text,
        "date" or "datetime2" or "datetimeoffset" => ColumnKind.Date,
        "bit" => ColumnKind.Bool,
        _ => ColumnKind.Other,
    };

    [GeneratedRegex(@"^GRANT (?<rights>.+?) ON (?<target>.+?) TO ")]
    private static partial Regex Grant();

    // Commas that are not inside a column list.
    [GeneratedRegex(@",\s*(?![^()]*\))")]
    private static partial Regex Separator();

    /// <summary>What the lines of SHOW GRANTS allow beyond reading.</summary>
    public static WriteCheckResult Judge(IReadOnlyList<string> grants)
    {
        var reasons = new List<string>();
        foreach (var line in grants)
        {
            var match = Grant().Match(line);
            if (!match.Success)
            {
                // A role: its rights are not listed here, so they cannot be vouched for.
                reasons.Add("It has a role whose rights could not be checked.");
                continue;
            }
            var target = match.Groups["target"].Value;
            foreach (var right in Separator().Split(match.Groups["rights"].Value))
            {
                var name = right.Split('(')[0].Trim();
                if (name is "SELECT" or "SHOW VIEW" or "USAGE") continue;
                if (target == "*.*" && name is "ALL PRIVILEGES" or "SUPER") reasons.Insert(0, WriteCheckResult.Administrator);
                else reasons.Add($"{target.Replace("`", "")}: {name}");
            }
            if (line.Contains("WITH GRANT OPTION", StringComparison.Ordinal))
                reasons.Add($"{target.Replace("`", "")}: GRANT OPTION");
        }
        return new WriteCheckResult(reasons.Distinct().Take(WriteCheckResult.MaximumReasons).ToList());
    }

    public async Task<WriteCheckResult> CheckWriteAsync(CancellationToken cancel = default)
    {
        await using var connection = await OpenAsync(cancel);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SHOW GRANTS FOR CURRENT_USER()";
            command.CommandTimeout = 30;
            var grants = new List<string>();
            await using var reader = await command.ExecuteReaderAsync(cancel);
            while (await reader.ReadAsync(cancel)) grants.Add(reader.GetString(0));
            return Judge(grants);
        }
        catch (MySqlException)
        {
            return new WriteCheckResult([WriteCheckResult.Unchecked]);
        }
    }

    /// <summary>A script for a database administrator. The app never runs it.</summary>
    public static string ReaderScript(string database, string login = "aidash_reader")
    {
        var name = ReaderScripts.OneLine(string.IsNullOrWhiteSpace(database) ? "yourdb" : database);
        // In a GRANT, _ and % in a database name are wildcards unless escaped.
        var db = "`" + name.Replace("`", "``").Replace("_", "\\_").Replace("%", "\\%") + "`";
        var user = "'" + ReaderScripts.OneLine(login).Replace("\\", "\\\\").Replace("'", "''") + "'";
        return $"""
            CREATE USER {user}@'%' IDENTIFIED BY '{ReaderScripts.PasswordPlaceholder}';
            GRANT SELECT, SHOW VIEW ON {db}.* TO {user}@'%';
            """;
    }

    /// <summary>A message that is safe to show: driver text can repeat what was typed.</summary>
    public static string Describe(Exception error) => error switch
    {
        MySqlException { Number: 1045 } => "The server did not accept that user name and password.",
        MySqlException { Number: 1044 or 1049 } => "The database could not be opened. Check its name and that this login may use it.",
        MySqlException { ErrorCode: MySqlErrorCode.UnableToConnectToHost } mysql when
            mysql.Message.Contains("SSL", StringComparison.Ordinal) || mysql.InnerException is System.Security.Authentication.AuthenticationException =>
            "A secure connection could not be made. If you know this server, tick \"Trust the server certificate\".",
        MySqlException { ErrorCode: MySqlErrorCode.UnableToConnectToHost } =>
            "The server could not be reached. Check its name and that it is running.",
        MySqlException mysql => $"MySQL error {mysql.Number}.",
        _ => "Could not connect.",
    };
}

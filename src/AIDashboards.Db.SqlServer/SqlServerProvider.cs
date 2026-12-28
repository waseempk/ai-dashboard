using System.Data;
using System.Globalization;
using AIDashboards.Core;
using Microsoft.Data.SqlClient;

namespace AIDashboards.Db.SqlServer;

public sealed class SqlServerProvider(ServerSettings settings) : IServerProvider
{
    private const int CatalogTimeoutSeconds = 10;
    private const int LockTimeoutError = 1222;

    public ISqlDialect Dialect { get; } = new SqlServerDialect();

    private string ConnectionString()
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = settings.Port is { } port ? $"{settings.Server},{port}" : settings.Server,
            InitialCatalog = settings.Database,
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = settings.TrustServerCertificate,
            ConnectTimeout = 10,
            ApplicationName = "AI Dashboards",
        };
        if (string.IsNullOrEmpty(settings.User)) builder.IntegratedSecurity = true;
        else
        {
            builder.UserID = settings.User;
            builder.Password = settings.Password ?? "";
        }
        return builder.ConnectionString;
    }

    public Task<WriteCheckResult> CheckWriteAsync(CancellationToken cancel = default) => SqlServerAccess.CheckAsync(this, cancel);

    internal async Task<SqlConnection> OpenAsync(CancellationToken cancel)
    {
        var connection = new SqlConnection(ConnectionString());
        try
        {
            await connection.OpenAsync(cancel);
            await using var session = connection.CreateCommand();
            // Give up quickly rather than queue behind the business's own work.
            session.CommandText = "SET LOCK_TIMEOUT 2000;";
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
        await using var command = connection.CreateCommand();
        command.CommandText = query.Query.Text;
        command.CommandTimeout = (int)timeout.TotalSeconds;
        foreach (var (name, value) in query.Query.Parameters) command.Parameters.Add(Parameter(name, value));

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
        catch (SqlException error) when (error.Number is -2 or LockTimeoutError)
        {
            throw new TimeoutException("This took too long and was stopped.");
        }
    }

    private static SqlParameter Parameter(string name, object value) => value switch
    {
        DateOnly date => new SqlParameter(name, SqlDbType.Date) { Value = date.ToDateTime(TimeOnly.MinValue) },
        // A fixed size avoids a new query plan for every text length.
        string text => new SqlParameter(name, SqlDbType.NVarChar, Math.Max(4000, text.Length)) { Value = text },
        _ => new SqlParameter(name, value),
    };

    /// <summary>The same value types as the other providers return.</summary>
    private static object Plain(object value) => value switch
    {
        byte number => (long)number,
        short number => (long)number,
        int number => (long)number,
        float number => (double)number,
        DateTime date => Text(date),
        DateTimeOffset date => Text(date.DateTime),
        _ => value,
    };

    private static string Text(DateTime date) => date.ToString(
        date.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    public async Task<SchemaCatalog> ReadCatalogAsync(CancellationToken cancel = default)
    {
        await using var connection = await OpenAsync(cancel);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = CatalogTimeoutSeconds;
        // Fixed text. The base type is used, so user-defined types are understood.
        command.CommandText = """
            SELECT s.name, o.name, c.name, TYPE_NAME(c.system_type_id),
                   CASE WHEN EXISTS (
                       SELECT 1 FROM sys.indexes i
                       JOIN sys.index_columns k ON k.object_id = i.object_id AND k.index_id = i.index_id AND k.key_ordinal > 0
                       WHERE i.object_id = o.object_id AND i.is_unique = 1 AND i.has_filter = 0 AND i.is_disabled = 0
                       GROUP BY i.index_id
                       HAVING COUNT(*) = 1 AND MIN(k.column_id) = c.column_id) THEN 1 ELSE 0 END
            FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            JOIN sys.columns c ON c.object_id = o.object_id
            WHERE o.type IN ('U', 'V') AND o.is_ms_shipped = 0
            ORDER BY s.name, o.name, c.column_id;
            """;

        var columns = new List<(string Schema, string Table, ColumnInfo Column)>();
        await using (var reader = await command.ExecuteReaderAsync(cancel))
        {
            while (await reader.ReadAsync(cancel))
                columns.Add((reader.GetString(0), reader.GetString(1),
                    new ColumnInfo(reader.GetString(2), Kind(reader.IsDBNull(3) ? "" : reader.GetString(3)), reader.GetInt32(4) == 1)));
        }

        return new SchemaCatalog(columns.GroupBy(c => (c.Schema, c.Table))
            .Select(t => new TableInfo(
                FullName(t.Key.Schema, t.Key.Table),
                t.Select(c => c.Column).ToList(), t.Key.Schema, t.Key.Table))
            .ToList());
    }

    public async Task<DatabaseStructure> ReadStructureAsync(CancellationToken cancel = default)
    {
        await using var connection = await OpenAsync(cancel);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = CatalogTimeoutSeconds;
        // Fixed text. Row counts come from statistics, so no user table is read here.
        command.CommandText = """
            SELECT s.name, o.name, c.name, TYPE_NAME(c.system_type_id), c.max_length,
                   CASE WHEN EXISTS (
                       SELECT 1 FROM sys.indexes i
                       JOIN sys.index_columns k ON k.object_id = i.object_id AND k.index_id = i.index_id
                       WHERE i.object_id = o.object_id AND i.is_primary_key = 1 AND k.column_id = c.column_id) THEN 1 ELSE 0 END,
                   CASE WHEN o.type = 'U' THEN
                       (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = o.object_id AND p.index_id IN (0, 1)) END
            FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            JOIN sys.columns c ON c.object_id = o.object_id
            WHERE o.type IN ('U', 'V') AND o.is_ms_shipped = 0
            ORDER BY s.name, o.name, c.column_id;

            SELECT ps.name, p.name, pc.name, rs.name, r.name, rc.name
            FROM sys.foreign_keys f
            JOIN sys.foreign_key_columns k ON k.constraint_object_id = f.object_id
            JOIN sys.objects p ON p.object_id = f.parent_object_id
            JOIN sys.schemas ps ON ps.schema_id = p.schema_id
            JOIN sys.columns pc ON pc.object_id = p.object_id AND pc.column_id = k.parent_column_id
            JOIN sys.objects r ON r.object_id = f.referenced_object_id
            JOIN sys.schemas rs ON rs.schema_id = r.schema_id
            JOIN sys.columns rc ON rc.object_id = r.object_id AND rc.column_id = k.referenced_column_id
            WHERE (SELECT COUNT(*) FROM sys.foreign_key_columns x WHERE x.constraint_object_id = f.object_id) = 1;
            """;

        var columns = new List<(string Schema, string Table, long? Rows, ColumnDetail Column)>();
        var keys = new List<ForeignKey>();
        await using (var reader = await command.ExecuteReaderAsync(cancel))
        {
            while (await reader.ReadAsync(cancel))
            {
                var type = reader.IsDBNull(3) ? "" : reader.GetString(3);
                int length = reader.GetInt16(4);
                if (type is "nchar" or "nvarchar" && length > 0) length /= 2;
                columns.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(6) ? null : reader.GetInt64(6),
                    new ColumnDetail(reader.GetString(2), type, Kind(type), length, reader.GetInt32(5) == 1)));
            }
            await reader.NextResultAsync(cancel);
            while (await reader.ReadAsync(cancel))
                keys.Add(new ForeignKey(
                    FullName(reader.GetString(0), reader.GetString(1)), reader.GetString(2),
                    FullName(reader.GetString(3), reader.GetString(4)), reader.GetString(5)));
        }

        var tables = columns.GroupBy(c => (c.Schema, c.Table))
            .Select(t => new TableDetail(FullName(t.Key.Schema, t.Key.Table), t.Key.Schema, t.Key.Table,
                t.Select(c => c.Column).ToList(), t.First().Rows))
            .ToList();
        return new DatabaseStructure(tables, keys);
    }

    private static string FullName(string schema, string table) => schema == "dbo" ? table : $"{schema}.{table}";

    private static ColumnKind Kind(string type) => type switch
    {
        "tinyint" or "smallint" or "int" or "bigint" or "decimal" or "numeric" or "money" or "smallmoney" or "float" or "real"
            => ColumnKind.Number,
        "char" or "varchar" or "nchar" or "nvarchar" => ColumnKind.Text,
        "date" or "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset" => ColumnKind.Date,
        "bit" => ColumnKind.Bool,
        _ => ColumnKind.Other,
    };

    /// <summary>A message that is safe to show: driver text can repeat what was typed.</summary>
    public static string Describe(Exception error) => error switch
    {
        SqlException { Number: 18456 } => "The server did not accept that user name and password. To use your Windows account, leave both empty.",
        SqlException { Number: 4060 } => "The database could not be opened. Check its name and that this login may use it.",
        SqlException sql when sql.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase) =>
            "The server's certificate is not trusted. If you know this server, tick \"Trust the server certificate\".",
        SqlException { Number: -2 or -1 or 2 or 53 } => "The server could not be reached. Check its name and that it is running.",
        // LocalDB reports its own failures with these numbers.
        SqlException { Number: -1983577849 or -1983577846 } =>
            "The local SQL Server, (localdb), did not start for this app. Run \"sqllocaldb start MSSQLLocalDB\" in a terminal and try again. " +
            "If it still fails, close this app and start it from a new terminal.",
        SqlException sql => $"SQL Server error {sql.Number}.",
        _ => "Could not connect.",
    };
}

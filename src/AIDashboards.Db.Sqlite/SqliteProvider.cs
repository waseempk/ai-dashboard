using System.Globalization;
using AIDashboards.Core;
using Microsoft.Data.Sqlite;
using SqlParser.Dialects;
using SQLitePCL;

namespace AIDashboards.Db.Sqlite;

public sealed class SqliteDialect : ISqlDialect
{
    private static readonly SQLiteDialect Parser = new();

    public string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    public string Amount(string expression) => $"ROUND({expression}, 4)";

    public string Bucket(string expression, string bucket, int financialYearStartMonth)
    {
        // Shifting by the financial year start makes month 1 the first month of the year.
        var shift = $"'start of month', '-{financialYearStartMonth - 1} months'";
        return bucket switch
        {
            "day" => $"strftime('%Y-%m-%d', {expression})",
            "week" => $"date({expression}, '-6 days', 'weekday 1')",
            "month" => $"strftime('%Y-%m', {expression})",
            "year" => $"strftime('%Y', {expression}, {shift})",
            "quarter" => $"strftime('%Y', {expression}, {shift}) || '-Q' || ((strftime('%m', {expression}, {shift}) + 2) / 3)",
            _ => throw new InvalidOperationException($"Unknown grouping '{bucket}'."),
        };
    }

    public string Average(string expression) => $"AVG({expression})";

    public string LimitPrefix(int rows) => "";

    public string LimitSuffix(int rows) => $"LIMIT {rows}";

    public void Verify(CompiledQuery compiled) => SqlParserGuard.Check(compiled, Parser);
}

/// <summary>Opens the file read-only and interrupts statements that run too long.</summary>
public sealed class SqliteProvider(string path) : IDatabaseProvider
{
    public ISqlDialect Dialect { get; } = new SqliteDialect();

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }

    public async Task<RawRows> ExecuteAsync(GuardedQuery query, TimeSpan timeout, CancellationToken cancel = default)
    {
        return await Task.Run(() =>
        {
            using var connection = Open();
            using var command = connection.CreateCommand();
            command.CommandText = query.Query.Text;
            command.CommandTimeout = (int)timeout.TotalSeconds;
            foreach (var (name, value) in query.Query.Parameters)
                command.Parameters.AddWithValue(name, value switch
                {
                    // SQLite has no date type, and stores a decimal parameter as text.
                    DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    decimal number => (double)number,
                    _ => value,
                });

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(timeout);
            using var interrupt = limit.Token.Register(() => raw.sqlite3_interrupt(connection.Handle));
            try
            {
                limit.Token.ThrowIfCancellationRequested();
                using var reader = command.ExecuteReader();
                var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
                var rows = new List<object?[]>();
                while (reader.Read())
                {
                    var row = new object?[reader.FieldCount];
                    for (var i = 0; i < row.Length; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    rows.Add(row);
                }
                return new RawRows(columns, rows);
            }
            catch (SqliteException error) when (error.SqliteErrorCode == raw.SQLITE_INTERRUPT)
            {
                cancel.ThrowIfCancellationRequested();
                throw new TimeoutException("This took too long and was stopped.");
            }
        }, cancel);
    }

    public Task<SchemaCatalog> ReadCatalogAsync(CancellationToken cancel = default) => Task.Run(() =>
    {
        using var connection = Open();
        var tables = new List<TableInfo>();
        foreach (var table in Query(connection,
                     "SELECT name FROM sqlite_master WHERE type IN ('table','view') AND name NOT LIKE 'sqlite!_%' ESCAPE '!'",
                     r => r.GetString(0)))
        {
            var columns = Query(connection, "SELECT name, type, pk FROM pragma_table_info(@table)",
                r => (Name: r.GetString(0), Type: r.GetString(1), Key: r.GetInt32(2)), ("@table", table));
            var singleKey = columns.Count(c => c.Key > 0) == 1;

            var unique = Query(connection,
                    "SELECT MIN(i.name) FROM pragma_index_list(@table) AS l JOIN pragma_index_info(l.name) AS i " +
                    "WHERE l.\"unique\" = 1 AND l.partial = 0 GROUP BY l.name HAVING COUNT(*) = 1",
                    r => r.IsDBNull(0) ? "" : r.GetString(0), ("@table", table))
                .ToHashSet();

            tables.Add(new TableInfo(table, columns
                .Select(c => new ColumnInfo(c.Name, Kind(c.Type), (singleKey && c.Key > 0) || unique.Contains(c.Name)))
                .ToList()));
        }
        return new SchemaCatalog(tables);
    }, cancel);

    private static List<T> Query<T>(SqliteConnection connection, string sql, Func<SqliteDataReader, T> read,
        params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        using var reader = command.ExecuteReader();
        var rows = new List<T>();
        while (reader.Read()) rows.Add(read(reader));
        return rows;
    }

    private static ColumnKind Kind(string declared)
    {
        var type = declared.ToUpperInvariant();
        if (type.Contains("BOOL") || type.Contains("BIT")) return ColumnKind.Bool;
        if (type.Contains("DATE") || type.Contains("TIME")) return ColumnKind.Date;
        if (type.Contains("CHAR") || type.Contains("TEXT") || type.Contains("CLOB")) return ColumnKind.Text;
        if (type.Contains("INT") || type.Contains("REAL") || type.Contains("NUM") || type.Contains("DEC") ||
            type.Contains("FLOA") || type.Contains("DOUB")) return ColumnKind.Number;
        return ColumnKind.Other;
    }
}

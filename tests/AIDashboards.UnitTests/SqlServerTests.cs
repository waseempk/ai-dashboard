using System.Globalization;
using System.Security.Cryptography;
using AIDashboards.Core;
using AIDashboards.Db;
using AIDashboards.Db.SqlServer;
using Microsoft.Data.SqlClient;

namespace AIDashboards.UnitTests;

/// <summary>
/// AIDASH_TEST_REQUIRE names the servers that must be there: "sqlserver", "servers" or both. Their tests then fail
/// without a server instead of being skipped, so an automatic run cannot pass without them.
/// </summary>
internal static class Required
{
    private static readonly string[] Names = (Environment.GetEnvironmentVariable("AIDASH_TEST_REQUIRE") ?? "")
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    public static readonly bool SqlServer = Names.Contains("sqlserver");
    public static readonly bool Servers = Names.Contains("servers");
}

/// <summary>Skipped, not passed, when there is no test server.</summary>
public sealed class SqlServerFactAttribute : FactAttribute
{
    public static readonly string Server =
        Environment.GetEnvironmentVariable("AIDASH_TEST_SQLSERVER") ?? @"(localdb)\AIDashboardsTest";

    private static readonly Lazy<bool> Available = new(() =>
    {
        try
        {
            using var connection = new SqlConnection(SqlServerDatabase.Admin("master"));
            connection.Open();
            return true;
        }
        catch (SqlException)
        {
            return false;
        }
    });

    public SqlServerFactAttribute()
    {
        if (!Required.SqlServer && !Available.Value) Skip = $"No SQL Server at {Server}.";
    }
}

/// <summary>A copy of the SQLite sample in a new SQL Server database, dropped afterwards.</summary>
public sealed class SqlServerDatabase : IDisposable
{
    private const string Schema = """
        CREATE TABLE Customers (Id int PRIMARY KEY, Name nvarchar(100) NOT NULL, CreatedDate date, IsTest bit);
        CREATE TABLE Products (Id int PRIMARY KEY, Name nvarchar(100) NOT NULL, StockQty int, ReorderLevel int, IsDiscontinued bit);
        CREATE TABLE Orders (Id int PRIMARY KEY, OrderNo varchar(20), CustomerId int, OrderDate datetime, Status varchar(20));
        CREATE TABLE OrderLines (Id int PRIMARY KEY, OrderId int, ProductId int, Quantity int, UnitPrice money);
        CREATE TABLE Shipments (Id int PRIMARY KEY, ShipmentNo varchar(20), OrderId int, PromisedDate date, ShippedDate datetime2, CancelledDate date);
        CREATE TABLE InvoiceStatus (Id int PRIMARY KEY, Name varchar(20));
        CREATE TABLE Invoices (Id int PRIMARY KEY, InvoiceNo varchar(20), CustomerId int, InvoiceDate date, DueDate date,
            InvoiceTotal decimal(12,2), CurrencyCode char(3), StatusId int, IsDeleted bit);
        CREATE TABLE Payments (Id int PRIMARY KEY, InvoiceId int, Amount decimal(12,2), PaidDate date, IsVoided bit);
        CREATE TABLE CreditNotes (Id int PRIMARY KEY, InvoiceId int, Amount decimal(12,2));
        """;

    private static readonly string[] Tables =
        ["Customers", "Products", "Orders", "OrderLines", "Shipments", "InvoiceStatus", "Invoices", "Payments", "CreditNotes"];

    private bool _created;

    public string Name { get; } = $"aidash_test_{Guid.NewGuid():N}";
    public SampleDatabase Sqlite { get; } = new();
    public SqlServerProvider Provider { get; }

    public SqlServerDatabase() : this(withSample: true)
    {
    }

    internal SqlServerDatabase(bool withSample)
    {
        Provider = new SqlServerProvider(Settings());
        // The attribute skips the tests; the fixture is still constructed.
        if (new SqlServerFactAttribute().Skip is not null) return;

        Sql($"CREATE DATABASE [{Name}]", database: "master");
        _created = true;
        if (!withSample) return;
        Sql(Schema);
        foreach (var table in Tables)
            foreach (var row in Sqlite.Sql($"SELECT * FROM {table}"))
                Sql($"INSERT INTO {table} VALUES ({string.Join(",", row.Select((_, i) => $"@{i}"))})",
                    parameters: row.Select((v, i) => new SqlParameter($"@{i}", v)).ToArray());
    }

    public ServerSettings Settings(string? user = null, string? password = null) =>
        new(SqlServerFactAttribute.Server, Name, user, password, TrustServerCertificate: true);

    public static string Admin(string database) => new SqlConnectionStringBuilder
    {
        DataSource = SqlServerFactAttribute.Server, InitialCatalog = database, IntegratedSecurity = true,
        TrustServerCertificate = true, ConnectTimeout = 30, Pooling = false,
    }.ConnectionString;

    public List<object[]> Sql(string sql, string? database = null, params SqlParameter[] parameters)
    {
        using var connection = new SqlConnection(Admin(database ?? Name));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddRange(parameters);
        using var reader = command.ExecuteReader();
        var rows = new List<object[]>();
        while (reader.Read())
        {
            var row = new object[reader.FieldCount];
            reader.GetValues(row);
            rows.Add(row);
        }
        return rows;
    }

    public static void ClearPools() => SqlConnection.ClearAllPools();

    public void Dispose()
    {
        if (_created)
            Sql($"ALTER DATABASE [{Name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Name}]", database: "master");
        Sqlite.Dispose();
    }
}

public sealed class SqlServerCardTests(SqlServerDatabase db) : IClassFixture<SqlServerDatabase>
{
    private static readonly string Today = SampleDatabase.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private Task<CardResult> Run(CardDefinition card, int yearStart = 1) =>
        new CardRunner(db.Provider).RunAsync(card, new QueryContext(SampleDatabase.Today, yearStart));

    private static object Comparable(CardResult result) => new
    {
        result.ItemCount,
        result.OldestItem,
        Summary = string.Join(";", result.Summary.Select(s =>
            $"{s.Currency}:{s.Count}:{string.Join(",", s.Measures.Values.Select(v => v?.ToString("0.00", CultureInfo.InvariantCulture)))}")),
        Series = string.Join(";", result.Series.Select(p =>
            $"{p.Currency}:{p.Label}:{p.Value.ToString("0.00", CultureInfo.InvariantCulture)}")),
    };

    [SqlServerFact]
    public async Task Unpaid_invoices_match_hand_written_tsql()
    {
        var result = await Run(db.Sqlite.Card("Unpaid invoices"));
        var expected = db.Sql($"""
            SELECT i.CurrencyCode, COUNT(*), SUM(x.balance)
            FROM Invoices i
            JOIN Customers c ON c.Id = i.CustomerId
            CROSS APPLY (SELECT i.InvoiceTotal
                - ISNULL((SELECT SUM(Amount) FROM Payments WHERE InvoiceId = i.Id AND IsVoided = 0), 0)
                - ISNULL((SELECT SUM(Amount) FROM CreditNotes WHERE InvoiceId = i.Id), 0) AS balance) x
            WHERE i.DueDate < '{Today}' AND i.StatusId NOT IN (1, 5) AND i.IsDeleted = 0 AND c.IsTest = 0 AND x.balance > 0
            GROUP BY i.CurrencyCode ORDER BY i.CurrencyCode
            """);

        Assert.Equal(expected.Select(r => ((string)r[0], (long)(int)r[1], (decimal)r[2])),
            result.Summary.Select(s => (s.Currency!, s.Count, s.Measures["owed"]!.Value)));
    }

    [SqlServerFact]
    public async Task Every_ready_made_card_gives_the_same_result_as_on_sqlite()
    {
        foreach (var card in AIDashboards.Db.Sqlite.SampleData.Cards())
            Assert.Equal(Comparable(await db.Sqlite.Run(card)), Comparable(await Run(card)));
    }

    [SqlServerFact]
    public async Task Detail_rows_are_the_same_as_on_sqlite()
    {
        var card = db.Sqlite.Card("Unpaid invoices");
        static string Flat(DetailRows rows) => string.Join("\n", rows.Rows.Select(r =>
            string.Join("|", r.Select(v => v is double or decimal ? $"{Convert.ToDecimal(v):0.00}" : v?.ToString()))).Order());

        var expected = await new CardRunner(db.Sqlite.Provider).RowsAsync(card, db.Sqlite.Context);
        var actual = await new CardRunner(db.Provider).RowsAsync(card, db.Sqlite.Context);

        Assert.Equal(Flat(expected), Flat(actual));
    }

    [SqlServerFact]
    public async Task Each_grouping_gives_the_same_labels_on_both_databases()
    {
        foreach (var bucket in new[] { "day", "week", "month", "quarter", "year" })
            foreach (var yearStart in new[] { 1, 4 })
            {
                var card = db.Sqlite.Card("Monthly sales") with { GroupBy = new GroupBy("InvoiceDate", bucket) };
                var sqlite = await new CardRunner(db.Sqlite.Provider).RunAsync(card, new QueryContext(SampleDatabase.Today, yearStart));
                Assert.Equal(Comparable(sqlite), Comparable(await Run(card, yearStart)));
            }
    }

    [SqlServerFact]
    public async Task A_date_chart_has_one_point_per_period_even_when_a_second_field_is_named()
    {
        var card = db.Sqlite.Card("Monthly sales");
        var split = card with { GroupBy = card.GroupBy! with { Key = "Id" } };

        var result = await Run(split);

        Assert.Equal(result.Series.Count, result.Series.Select(p => (p.Currency, p.Label)).Distinct().Count());
        Assert.Equal(Comparable(await Run(card)), Comparable(result));
    }

    [Fact]
    public void A_saved_chart_with_a_repeated_month_is_drawn_as_one_total()
    {
        var card = new CardDefinition
        {
            GroupBy = new GroupBy("Date", "month"),
            Filters = [new Filter { Field = "Date", Op = ">=", Value = System.Text.Json.JsonSerializer.SerializeToElement(new { date = "startOfMonth" }) }],
        };
        var result = new CardResult(0, null, [], [new SeriesPoint(null, "2026-01", 2), new SeriesPoint(null, "2026-01", 3)]);

        var drawn = AIDashboards.Web.Services.Display.Points(card, result, null, new DateOnly(2026, 1, 15));

        // January is not over, so it is told in words.
        Assert.Equal((0, "January so far: 5"), (drawn.Labels.Length, drawn.SoFar));
    }

    private static AIDashboards.Web.Services.ChartPoints Drawn(string bucket, DateOnly today, int yearStart, params (string Label, decimal Value)[] points) =>
        AIDashboards.Web.Services.Display.Points(new CardDefinition { GroupBy = new GroupBy("Date", bucket), Measures = [new Measure("total", "sum", "Total")] },
            new CardResult(1, null, [], points.Select(p => new SeriesPoint("EUR", p.Label, p.Value)).ToList()), "EUR", today, yearStart);

    [Theory]
    // 15 June 2026 is a Monday, and 21 June the Sunday of the same week.
    [InlineData("day", 21, 1, "2026-06-20", "2026-06-21", "Today")]
    [InlineData("week", 15, 1, "2026-06-08", "2026-06-15", "This week")]
    [InlineData("week", 21, 1, "2026-06-08", "2026-06-15", "This week")]
    [InlineData("month", 21, 1, "2026-05", "2026-06", "June")]
    [InlineData("quarter", 21, 1, "2026-Q1", "2026-Q2", "2026-Q2")]
    [InlineData("quarter", 21, 4, "2025-Q4", "2026-Q1", "2026-Q1")]
    [InlineData("quarter", 21, 7, "2025-Q3", "2025-Q4", "2025-Q4")]
    [InlineData("year", 21, 1, "2025", "2026", "2026")]
    [InlineData("year", 21, 7, "2024", "2025", "2025")]
    public void The_period_that_is_not_over_is_told_in_words_and_not_drawn(string bucket, int day, int yearStart, string whole, string running, string name)
    {
        var drawn = Drawn(bucket, new DateOnly(2026, 6, day), yearStart, (whole, 900), (running, 12.5m));
        Assert.Equal([whole], drawn.Labels);
        Assert.Equal([900d], drawn.Values);
        Assert.Equal($"{name} so far: EUR 12.50", drawn.SoFar);
    }

    [Fact]
    public void The_trend_compares_whole_months_and_finished_periods_are_all_drawn()
    {
        var card = new CardDefinition { GroupBy = new GroupBy("Date", "month") };
        var today = new DateOnly(2026, 6, 2);
        var drawn = Drawn("month", today, 1, ("2026-04", 100), ("2026-05", 150), ("2026-06", 1));
        Assert.Equal(("▲ Up 50%: 2026-05 against 2026-04", true), AIDashboards.Web.Services.Display.Trend(card, drawn));
        var old = Drawn("month", today, 1, ("2026-04", 100), ("2026-05", 150));
        Assert.Equal((2, null), (old.Labels.Length, old.SoFar));
    }

    [Fact]
    public void Months_without_sales_are_zero_and_a_watched_card_says_nothing_of_this_month()
    {
        var card = new CardDefinition
        {
            GroupBy = new GroupBy("Date", "month"),
            Filters = [new Filter { Field = "Date", Op = ">=", Value = System.Text.Json.JsonSerializer.SerializeToElement(new { date = "startOfMonth", offsetMonths = -3 }) }],
        };
        var result = new CardResult(1, null, [], [new SeriesPoint(null, "2026-03", 7), new SeriesPoint(null, "2026-05", 9)]);
        var drawn = AIDashboards.Web.Services.Display.Points(card, result, null, new DateOnly(2026, 6, 15));
        Assert.Equal(["Mar", "Apr", "May"], drawn.Labels);
        Assert.Equal([7d, 0d, 9d], drawn.Values);
        Assert.Equal("June so far: 0", drawn.SoFar);
        var watched = AIDashboards.Web.Services.Display.Points(card with { Watch = new Watch("down", 10) }, result, null, new DateOnly(2026, 6, 15));
        Assert.Equal((3, null), (watched.Labels.Length, watched.SoFar));
    }

    [SqlServerFact]
    public async Task An_average_of_whole_numbers_keeps_its_decimals()
    {
        var card = db.Sqlite.Card("Low stock") with { Filters = [], Measures = [new Measure("average", "avg", "StockQty")] };
        var result = await Run(card);
        var expected = (decimal)db.Sql("SELECT ROUND(AVG(CAST(StockQty AS decimal(18,6))), 4) FROM Products")[0][0];
        Assert.Equal(expected, result.Summary[0].Measures["average"]);
    }

    [SqlServerFact]
    public async Task A_table_outside_dbo_is_found_and_quoted()
    {
        db.Sql("CREATE SCHEMA [stock room]");
        db.Sql("CREATE TABLE [stock room].[odd]]name] (Id int PRIMARY KEY, Qty int); INSERT INTO [stock room].[odd]]name] VALUES (1, 3)");
        var card = db.Sqlite.Card("Low stock") with { Source = "stock room.odd]name", Filters = [], Detail = ["Qty"] };
        Assert.Equal(1, (await Run(card)).ItemCount);
    }
}

public sealed class SqlServerAccessTests(SqlServerDatabase db) : IClassFixture<SqlServerDatabase>
{
    /// <summary>Runs the script the app shows, so the script itself is tested.</summary>
    private async Task WithReader(Func<SqlServerProvider, string, Task> test)
    {
        var login = $"aidash_test_{Guid.NewGuid():N}";
        var password = "T1!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "a";
        var script = SqlServerAccess.ReaderScript(db.Name, login).Replace(SqlServerAccess.PasswordPlaceholder, password);
        try
        {
            foreach (var batch in script.ReplaceLineEndings("\n").Split("\nGO\n")) db.Sql(batch, database: "master");
            await test(new SqlServerProvider(db.Settings(login, password)), login);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            db.Sql($"IF USER_ID('{login}') IS NOT NULL DROP USER [{login}]");
            db.Sql($"IF SUSER_ID('{login}') IS NOT NULL DROP LOGIN [{login}]", database: "master");
        }
    }

    [SqlServerFact]
    public Task The_scripted_login_can_only_read_and_can_run_every_card() => WithReader(async (provider, _) =>
    {
        var check = await SqlServerAccess.CheckAsync(provider);
        Assert.Empty(check.Reasons);
        foreach (var card in AIDashboards.Db.Sqlite.SampleData.Cards())
            await new CardRunner(provider).RunAsync(card, db.Sqlite.Context);
    });

    [SqlServerFact]
    public Task A_login_using_the_built_in_reader_role_is_explained_not_passed() => WithReader(async (provider, login) =>
    {
        db.Sql($"ALTER ROLE db_datareader ADD MEMBER [{login}]");
        var check = await SqlServerAccess.CheckAsync(provider);
        Assert.True(check.CanWrite);
        Assert.True(check.OnlyBuiltInRoleSchemas, string.Join("; ", check.Reasons));
    });

    [SqlServerFact]
    public async Task A_windows_administrator_is_reported_first_as_an_administrator()
    {
        var check = await SqlServerAccess.CheckAsync(db.Provider);
        Assert.True(check.CanWrite && check.IsAdministrator);
        Assert.Equal(WriteCheckResult.Administrator, check.Reasons[0]);
    }

    [SqlServerFact]
    public Task The_script_stops_writes_even_if_someone_grants_one_later() => WithReader(async (provider, login) =>
    {
        db.Sql($"GRANT INSERT ON dbo.CreditNotes TO [{login}]");

        Assert.Empty((await SqlServerAccess.CheckAsync(provider)).Reasons);
        await using var connection = await provider.OpenAsync(default);
        await using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO dbo.CreditNotes VALUES (900, 1, 1)";
        await Assert.ThrowsAsync<SqlException>(() => insert.ExecuteNonQueryAsync());
    });

    // Each case adds one right to a login that can only read.
    [SqlServerFact]
    public async Task Every_kind_of_write_right_is_noticed()
    {
        db.Sql("CREATE PROCEDURE dbo.DoSomething AS SELECT 1");
        string[] grants =
        [
            "GRANT INSERT ON dbo.Products TO [{0}]",
            "GRANT UPDATE ON dbo.Products (StockQty) TO [{0}]",
            "GRANT EXECUTE ON dbo.DoSomething TO [{0}]",
            "GRANT ALTER ON SCHEMA::dbo TO [{0}]",
            "GRANT CREATE TABLE TO [{0}]",
            "ALTER ROLE db_ddladmin ADD MEMBER [{0}]",
            "GRANT IMPERSONATE ON USER::dbo TO [{0}]",
        ];
        foreach (var grant in grants)
            await WithReader(async (provider, login) =>
            {
                // Without this the script's DENY would override the grant being tested.
                db.Sql($"REVOKE INSERT, UPDATE, DELETE FROM [{login}]");
                db.Sql(string.Format(CultureInfo.InvariantCulture, grant, login));
                var check = await SqlServerAccess.CheckAsync(provider);
                Assert.True(check.CanWrite && !check.OnlyBuiltInRoleSchemas, grant);
            });
    }

    [Fact]
    public void Names_cannot_break_out_of_the_script()
    {
        var script = SqlServerAccess.ReaderScript("a]\nGO\nDROP DATABASE x;--");
        Assert.Contains("USE [a]]GODROP DATABASE x;--];", script);
    }

    [Fact]
    public void Settings_never_print_the_password() =>
        Assert.DoesNotContain("hunter", new ServerSettings("s", "d", "u", "hunter2").ToString());
}

public sealed class ScriptDomGuardTests
{
    private static void Check(string sql) => QueryGuard.Check(
        new CompiledQuery(new SqlQuery(sql, new Dictionary<string, object>()),
            new HashSet<(string?, string)> { ("dbo", "T") }, new HashSet<string> { "dbo", "T", "a", "x", "s" }),
        new SqlServerDialect());

    [Fact]
    public void Accepts_a_plain_limited_select() =>
        Check("SELECT TOP (10) COUNT(*) AS [x] FROM [dbo].[T] AS [s] WHERE [s].[a] > @p0");

    [Theory]
    [InlineData("SELECT TOP (10) a FROM dbo.T; DELETE FROM dbo.T")]
    [InlineData("SELECT TOP (10) a FROM dbo.T SELECT TOP (10) a FROM dbo.T")]
    [InlineData("SELECT TOP (10) a FROM dbo.T\nGO\nDROP TABLE dbo.T")]
    [InlineData("DELETE FROM dbo.T")]
    [InlineData("UPDATE dbo.T SET a = 1")]
    [InlineData("INSERT INTO dbo.T (a) VALUES (1)")]
    [InlineData("EXEC sp_who")]
    [InlineData("SELECT TOP (10) a INTO x FROM dbo.T")]
    [InlineData("WITH x AS (SELECT a FROM dbo.T) DELETE FROM x")]
    [InlineData("WITH x AS (SELECT a FROM dbo.T) SELECT TOP (10) a FROM x")]
    [InlineData("SELECT a FROM dbo.T")]
    [InlineData("SELECT TOP (1000000) a FROM dbo.T")]
    [InlineData("SELECT TOP (10) PERCENT a FROM dbo.T")]
    [InlineData("SELECT TOP (10) WITH TIES a FROM dbo.T ORDER BY a")]
    [InlineData("SELECT TOP (10) a FROM dbo.T WITH (NOLOCK)")]
    [InlineData("SELECT TOP (10) a FROM dbo.T WITH (UPDLOCK, TABLOCKX)")]
    [InlineData("SELECT TOP (10) a FROM dbo.T OPTION (RECOMPILE)")]
    [InlineData("SELECT TOP (10) a FROM dbo.T FOR XML AUTO")]
    [InlineData("SELECT TOP (10) a FROM dbo.T UNION SELECT a FROM dbo.T")]
    [InlineData("SELECT TOP (10) a FROM dbo.Secret")]
    [InlineData("SELECT TOP (10) a FROM T")]
    [InlineData("SELECT TOP (10) a FROM other.dbo.T")]
    [InlineData("SELECT TOP (10) a FROM linked.other.dbo.T")]
    [InlineData("SELECT TOP (10) password FROM dbo.T")]
    [InlineData("SELECT TOP (10) * FROM dbo.T")]
    [InlineData("SELECT TOP (10) s.* FROM dbo.T AS s")]
    [InlineData("SELECT TOP (10) SUM(*) FROM dbo.T")]
    [InlineData("SELECT TOP (10) @x = a FROM dbo.T")]
    [InlineData("SELECT TOP (10) @@VERSION FROM dbo.T")]
    [InlineData("SELECT TOP (10) SUSER_SNAME() FROM dbo.T")]
    [InlineData("SELECT TOP (10) dbo.DoSomething(a) FROM dbo.T")]
    [InlineData("SELECT TOP (10) NEXT VALUE FOR x FROM dbo.T")]
    [InlineData("SELECT TOP (10) a FROM OPENROWSET('SQLNCLI', 'x', 'SELECT 1') AS s")]
    [InlineData("SELECT TOP (10) a FROM dbo.T WHERE a IN (SELECT a FROM dbo.T)")]
    [InlineData("SELECT TOP (10) a FROM dbo.T /* hidden */")]
    [InlineData("SELECT TOP (10) a FROM dbo.T -- tail")]
    [InlineData("this is not sql")]
    public void Rejects(string sql) => Assert.Throws<QueryRejectedException>(() => Check(sql));
}

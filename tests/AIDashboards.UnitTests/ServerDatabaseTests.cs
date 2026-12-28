using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIDashboards.Core;
using AIDashboards.Db;
using AIDashboards.Db.MySql;
using AIDashboards.Db.Postgres;
using MySqlConnector;
using Npgsql;

namespace AIDashboards.UnitTests;

public enum Engine { Postgres, MySql, MariaDb }

/// <summary>
/// Test servers on this computer. The password comes from AIDASH_TEST_DB_PASSWORD; without it, or without
/// the server, the tests are skipped, not passed. See README.
/// </summary>
internal static class TestServers
{
    public static readonly string? Password = Environment.GetEnvironmentVariable("AIDASH_TEST_DB_PASSWORD");

    public static int Port(Engine engine) => engine switch { Engine.Postgres => 55432, Engine.MySql => 53306, _ => 53307 };

    private static readonly Dictionary<Engine, Lazy<bool>> Reachable = Enum.GetValues<Engine>()
        .ToDictionary(e => e, e => new Lazy<bool>(() =>
        {
            if (string.IsNullOrEmpty(Password)) return false;
            try
            {
                using var connection = Admin(e, null);
                connection.Open();
                return true;
            }
            catch (DbException)
            {
                return false;
            }
        }));

    public static bool Available(Engine engine) => Required.Servers || Reachable[engine].Value;

    public static DbConnection Admin(Engine engine, string? database) => engine == Engine.Postgres
        ? new NpgsqlConnection($"Host=127.0.0.1;Port={Port(engine)};Database={database ?? "postgres"};Username=postgres;Password={Password};Pooling=false")
        : new MySqlConnection($"Server=127.0.0.1;Port={Port(engine)};Database={database ?? "mysql"};User ID=root;Password={Password};Pooling=false");
}

public sealed class PostgresTheoryAttribute : FactAttribute
{
    public PostgresTheoryAttribute()
    {
        if (!TestServers.Available(Engine.Postgres)) Skip = "No PostgreSQL test server.";
    }
}

/// <summary>A theory that runs once per server that is available.</summary>
public sealed class ServersAttribute : Xunit.Sdk.DataAttribute
{
    public override IEnumerable<object[]> GetData(System.Reflection.MethodInfo method) =>
        Enum.GetValues<Engine>().Where(TestServers.Available).Select(e => new object[] { e });
}

public sealed class ServerTheoryAttribute : TheoryAttribute
{
    public ServerTheoryAttribute()
    {
        if (!Enum.GetValues<Engine>().Any(TestServers.Available)) Skip = "No PostgreSQL, MySQL or MariaDB test server.";
    }
}

/// <summary>A new database on a test server, dropped afterwards.</summary>
internal sealed class ServerDatabase : IDisposable
{
    public Engine Engine { get; }
    public string Name { get; } = $"aidash_test_{Guid.NewGuid():N}";
    public SampleDatabase Sqlite { get; } = new();

    public ServerDatabase(Engine engine, bool withSample = true)
    {
        Engine = engine;
        Run($"CREATE DATABASE {Name}", server: true);
        if (withSample) CopySample();
    }

    public ServerSettings Settings(string user, string password) => new("127.0.0.1", Name, user, password, Port: TestServers.Port(Engine));

    public ServerSettings AdminSettings => Settings(Engine == Engine.Postgres ? "postgres" : "root", TestServers.Password!);

    public IServerProvider Provider(ServerSettings? settings = null, string timeZone = "") => Engine == Engine.Postgres
        ? new PostgresProvider(settings ?? AdminSettings, timeZone)
        : new MySqlProvider(settings ?? AdminSettings, timeZone);

    /// <summary>Test SQL is written with "double quotes"; MySQL gets backticks.</summary>
    public string Sql(string text) => Engine == Engine.Postgres ? text : text.Replace('"', '`');

    public List<object[]> Run(string sql, bool server = false)
    {
        using var connection = TestServers.Admin(Engine, server ? null : Name);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = Sql(sql);
        using var reader = command.ExecuteReader();
        var rows = new List<object[]>();
        do
        {
            while (reader.Read())
            {
                var row = new object[reader.FieldCount];
                reader.GetValues(row);
                rows.Add(row);
            }
        }
        while (reader.NextResult());
        return rows;
    }

    public static string Literal(object value) => value switch
    {
        DBNull => "NULL",
        // Quoted even for numbers, so each server converts to the column's own type.
        _ => "'" + Convert.ToString(value, CultureInfo.InvariantCulture)!.Replace("'", "''") + "'",
    };

    private void CopySample()
    {
        var (boolean, moment, money) = Engine == Engine.Postgres ? ("boolean", "timestamp", "money") : ("boolean", "datetime", "decimal(19,4)");
        Run($"""
            CREATE TABLE "Customers" ("Id" int PRIMARY KEY, "Name" varchar(100) NOT NULL, "CreatedDate" date, "IsTest" {boolean});
            CREATE TABLE "Products" ("Id" int PRIMARY KEY, "Name" varchar(100) NOT NULL, "StockQty" int, "ReorderLevel" int, "IsDiscontinued" {boolean});
            CREATE TABLE "Orders" ("Id" int PRIMARY KEY, "OrderNo" varchar(20), "CustomerId" int, "OrderDate" {moment}, "Status" varchar(20));
            CREATE TABLE "OrderLines" ("Id" int PRIMARY KEY, "OrderId" int, "ProductId" int, "Quantity" int, "UnitPrice" {money});
            CREATE TABLE "Shipments" ("Id" int PRIMARY KEY, "ShipmentNo" varchar(20), "OrderId" int, "PromisedDate" date, "ShippedDate" {moment}, "CancelledDate" date);
            CREATE TABLE "InvoiceStatus" ("Id" int PRIMARY KEY, "Name" varchar(20));
            CREATE TABLE "Invoices" ("Id" int PRIMARY KEY, "InvoiceNo" varchar(20), "CustomerId" int, "InvoiceDate" date, "DueDate" date,
                "InvoiceTotal" decimal(12,2), "CurrencyCode" char(3), "StatusId" int, "IsDeleted" {boolean});
            CREATE TABLE "Payments" ("Id" int PRIMARY KEY, "InvoiceId" int, "Amount" decimal(12,2), "PaidDate" date, "IsVoided" {boolean});
            CREATE TABLE "CreditNotes" ("Id" int PRIMARY KEY, "InvoiceId" int, "Amount" decimal(12,2));
            """);
        foreach (var table in new[] { "Customers", "Products", "Orders", "OrderLines", "Shipments", "InvoiceStatus", "Invoices", "Payments", "CreditNotes" })
            Insert(table, Sqlite.Sql($"SELECT * FROM {table}").Select(row => row.Select(Literal)));
    }

    public void Insert(string table, IEnumerable<IEnumerable<string>> rows)
    {
        foreach (var batch in rows.Chunk(500))
            Run($"INSERT INTO \"{table}\" VALUES {string.Join(",", batch.Select(r => $"({string.Join(",", r)})"))}");
    }

    /// <summary>Runs the script the app shows, so the script itself is tested.</summary>
    public async Task WithReader(Func<IServerProvider, string, Task> test)
    {
        var login = $"aidash_t_{Guid.NewGuid():N}"[..30];
        var password = "T1!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "a";
        var script = Engine == Engine.Postgres ? PostgresProvider.ReaderScript(Name, login) : MySqlProvider.ReaderScript(Name, login);
        try
        {
            using (var connection = TestServers.Admin(Engine, Name))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = script.Replace(ReaderScripts.PasswordPlaceholder, password);
                command.ExecuteNonQuery();
            }
            await test(Provider(Settings(login, password)), login);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            MySqlConnection.ClearAllPools();
            Run(Engine == Engine.Postgres ? $"DROP OWNED BY {login}; DROP ROLE {login}" : $"DROP USER IF EXISTS '{login}'@'%'");
        }
    }

    public void Dispose()
    {
        NpgsqlConnection.ClearAllPools();
        MySqlConnection.ClearAllPools();
        Run(Engine == Engine.Postgres ? $"DROP DATABASE IF EXISTS {Name} WITH (FORCE)" : $"DROP DATABASE IF EXISTS {Name}", server: true);
        Sqlite.Dispose();
    }
}

public sealed class ServerCardTests
{
    private static object Comparable(CardResult result) => new
    {
        result.ItemCount,
        result.OldestItem,
        Summary = string.Join(";", result.Summary.Select(s =>
            $"{s.Currency}:{s.Count}:{string.Join(",", s.Measures.Values.Select(v => v?.ToString("0.00", CultureInfo.InvariantCulture)))}")),
        Series = string.Join(";", result.Series.Select(p =>
            $"{p.Currency}:{p.Label}:{p.Value.ToString("0.00", CultureInfo.InvariantCulture)}")),
    };

    private static Task<CardResult> Run(IDatabaseProvider provider, CardDefinition card, int yearStart = 1) =>
        new CardRunner(provider).RunAsync(card, new QueryContext(SampleDatabase.Today, yearStart));

    [ServerTheory, Servers]
    public async Task Cards_and_rows_give_the_same_result_as_on_sqlite(Engine engine)
    {
        using var db = new ServerDatabase(engine);
        var provider = db.Provider();
        foreach (var card in AIDashboards.Db.Sqlite.SampleData.Cards())
            Assert.Equal(Comparable(await db.Sqlite.Run(card)), Comparable(await Run(provider, card)));

        var unpaid = db.Sqlite.Card("Unpaid invoices");
        static string Flat(DetailRows rows) => string.Join("\n", rows.Rows.Select(r =>
            string.Join("|", r.Select(v => v is double or decimal ? $"{Convert.ToDecimal(v):0.00}" : v?.ToString()))).Order());
        Assert.Equal(Flat(await new CardRunner(db.Sqlite.Provider).RowsAsync(unpaid, db.Sqlite.Context)),
            Flat(await new CardRunner(provider).RowsAsync(unpaid, db.Sqlite.Context)));

        foreach (var bucket in new[] { "day", "week", "month", "quarter", "year" })
            foreach (var yearStart in new[] { 1, 4 })
            {
                var card = db.Sqlite.Card("Monthly sales") with { GroupBy = new GroupBy("InvoiceDate", bucket) };
                var sqlite = await new CardRunner(db.Sqlite.Provider).RunAsync(card, new QueryContext(SampleDatabase.Today, yearStart));
                Assert.Equal(Comparable(sqlite), Comparable(await Run(provider, card, yearStart)));
            }

        var average = db.Sqlite.Card("Low stock") with { Filters = [], Measures = [new Measure("average", "avg", "StockQty")] };
        Assert.Equal((await db.Sqlite.Run(average)).Summary[0].Measures["average"]!.Value,
            (await Run(provider, average)).Summary[0].Measures["average"]!.Value, 2);
    }

    [ServerTheory, Servers]
    public async Task The_scripted_login_can_only_read_and_can_run_every_card(Engine engine)
    {
        using var db = new ServerDatabase(engine);
        await db.WithReader(async (provider, _) =>
        {
            var check = await provider.CheckWriteAsync();
            Assert.Empty(check.Reasons);
            foreach (var card in AIDashboards.Db.Sqlite.SampleData.Cards()) await Run(provider, card);
        });

        var administrator = await db.Provider().CheckWriteAsync();
        Assert.True(administrator.IsAdministrator, string.Join("; ", administrator.Reasons));
    }

    // Each case adds one right to a login that can only read.
    [ServerTheory, Servers]
    public async Task Every_kind_of_write_right_is_noticed(Engine engine)
    {
        using var db = new ServerDatabase(engine);
        var role = $"aidash_r_{Guid.NewGuid():N}"[..30];
        if (engine == Engine.Postgres)
            db.Run($"CREATE ROLE {role}; GRANT DELETE ON \"Products\" TO {role}");
        else
        {
            db.Run("CREATE PROCEDURE \"DoSomething\"() SELECT 1");
            db.Run($"CREATE ROLE {role}");
        }

        string[] grants = engine == Engine.Postgres
            ?
            [
                "GRANT INSERT ON \"Products\" TO {0}",
                "GRANT UPDATE (\"StockQty\") ON \"Products\" TO {0}",
                "GRANT TRUNCATE ON \"Payments\" TO {0}",
                "GRANT CREATE ON SCHEMA public TO {0}",
                $"GRANT CREATE ON DATABASE {db.Name} TO {{0}}",
                "GRANT pg_write_all_data TO {0}",
                "ALTER ROLE {0} CREATEDB",
                // Not inherited, but the login can switch to it.
                $"GRANT {role} TO {{0}} WITH INHERIT FALSE, SET TRUE",
            ]
            :
            [
                $"GRANT INSERT ON {db.Name}.\"Products\" TO {{0}}",
                $"GRANT UPDATE (\"StockQty\") ON {db.Name}.\"Products\" TO {{0}}",
                $"GRANT EXECUTE ON {db.Name}.* TO {{0}}",
                $"GRANT CREATE ON {db.Name}.* TO {{0}}",
                "GRANT FILE ON *.* TO {0}",
                $"GRANT SELECT ON {db.Name}.* TO {{0}} WITH GRANT OPTION",
                $"GRANT {role} TO {{0}}",
            ];
        try
        {
            foreach (var grant in grants)
                await db.WithReader(async (provider, login) =>
                {
                    db.Run(string.Format(CultureInfo.InvariantCulture, grant, engine == Engine.Postgres ? login : $"'{login}'@'%'"));
                    var check = await provider.CheckWriteAsync();
                    Assert.True(check.CanWrite, grant);
                });
        }
        finally
        {
            db.Run(engine == Engine.Postgres ? $"DROP OWNED BY {role}; DROP ROLE {role}" : $"DROP ROLE {role}");
        }
    }

    [ServerTheory, Servers]
    public async Task A_session_of_the_app_cannot_write_even_with_the_right_to(Engine engine)
    {
        using var db = new ServerDatabase(engine);
        const string Insert = "INSERT INTO \"CreditNotes\" VALUES (900, 1, 1)";
        var provider = db.Provider();
        await using DbConnection connection = provider is PostgresProvider postgres
            ? await postgres.OpenAsync(default)
            : await ((MySqlProvider)provider).OpenAsync(default);
        await using var command = connection.CreateCommand();
        command.CommandText = db.Sql(Insert);
        await Assert.ThrowsAnyAsync<DbException>(() => command.ExecuteNonQueryAsync());
    }

    [PostgresTheory]
    public async Task A_moment_with_a_time_zone_belongs_to_the_business_day()
    {
        using var db = new ServerDatabase(Engine.Postgres, withSample: false);
        db.Run("CREATE TABLE \"Events\" (\"Id\" int PRIMARY KEY, \"At\" timestamptz, \"Kind\" text); " +
               "INSERT INTO \"Events\" VALUES (1, '2026-06-14T22:30:00Z', 'a')");
        var card = db.Sqlite.Card("Low stock") with
        {
            Source = "Events", Filters = [], Detail = ["At"], Lookups = [], AgeFrom = "At", Measures = [new Measure("count", "count", null)],
        };
        var result = await new CardRunner(db.Provider(timeZone: "Pakistan Standard Time"))
            .RunAsync(card, new QueryContext(SampleDatabase.Today));
        Assert.Equal(new DateOnly(2026, 6, 15), result.OldestItem);
    }

    [ServerTheory, Servers]
    public async Task A_500_table_database_is_studied_within_the_limits(Engine engine)
    {
        using var db = new ServerDatabase(engine, withSample: false);
        var postgres = engine == Engine.Postgres;
        var identity = postgres ? "int GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY" : "int AUTO_INCREMENT PRIMARY KEY";
        var moment = postgres ? "timestamp" : "datetime";
        var status = postgres ? "text" : "varchar(10)";
        db.Run($"""
            CREATE TABLE "Customers" ("Id" {identity}, "Name" varchar(100), "CreatedDate" date);
            CREATE TABLE "Products" ("Id" {identity}, "Name" varchar(100), "UnitCode" varchar(5));
            CREATE TABLE "Invoices" ("Id" {identity}, "CustomerId" int, "InvoiceDate" date, "StatusId" smallint, "Total" decimal(12,2));
            CREATE TABLE "Payments" ("Id" {identity}, "InvoiceId" int, "Amount" decimal(12,2), "PaidDate" date,
                FOREIGN KEY ("InvoiceId") REFERENCES "Invoices"("Id"));
            CREATE TABLE "Orders" ("Id" {identity}, "cust_id" int, "OrderDate" {moment}, "Status" {status});
            CREATE TABLE "OrderLines" ("Id" {identity}, "OrderId" int, "ProductId" int, "Qty" int);
            CREATE TABLE "Shipments" ("Id" {identity}, "OrderId" int, "ShippedDate" date);
            CREATE TABLE "Invoices_bak" ("Id" int PRIMARY KEY, "CustomerId" int);
            CREATE TABLE "Refunds" ("Id" int PRIMARY KEY, "InvoiceId" int);
            """);

        var today = new DateOnly(2026, 6, 15);
        string Day(int back) => $"'{today.AddDays(-back):yyyy-MM-dd}'";
        IEnumerable<IEnumerable<string>> Rows(int count, Func<int, string[]> row) => Enumerable.Range(1, count).Select(row);
        db.Insert("Customers", Rows(40, i => [$"{i}", $"'Customer {i}'", Day(i)]));
        db.Insert("Products", Rows(30, i => [$"{i}", $"'Product {i}'", i % 2 == 0 ? "'EA'" : "'BOX'"]));
        db.Insert("Invoices", Rows(200, i => [$"{i}", $"{i % 40 + 1}", Day(i), $"{i % 4}", $"{i * 10}"]));
        db.Insert("Payments", Rows(200, i => [$"{i}", $"{i}", "5", Day(14)]));
        db.Insert("Orders", Rows(200, i => [$"{i}", $"{i % 40 + 1}", Day(i), new[] { "'NEW'", "'DONE'", "'CANCELLED'" }[i % 3]]));
        db.Insert("OrderLines", Rows(200, i => [$"{i}", $"{i}", $"{i % 30 + 1}", $"{i}"]));
        // These order numbers do not exist, so no link may be claimed.
        db.Insert("Shipments", Rows(200, i => [$"{i}", $"{i + 100000}", Day(14)]));
        db.Insert("Invoices_bak", Rows(200, i => [$"{i}", $"{i % 40 + 1}"]));

        var filler = new StringBuilder();
        for (var i = 1; i <= 491; i++)
        {
            filler.Append($"CREATE TABLE tbl_{i:000} (\"Id\" int PRIMARY KEY, \"SomeDate\" date, \"Code\" smallint);");
            filler.Append($"INSERT INTO tbl_{i:000} VALUES (1, '2020-01-01', 1), (2, '2020-01-02', 1), (3, '2020-01-03', 1);");
        }
        db.Run(filler.ToString());
        // Row estimates, which the servers otherwise gather in their own time.
        db.Run(postgres ? "ANALYZE" : "ANALYZE TABLE \"Customers\", \"Orders\", \"Invoices\", \"Refunds\"");

        await db.WithReader(async (provider, _) =>
        {
            Assert.Empty((await provider.CheckWriteAsync()).Reasons);
            var result = await new SchemaAnalyser(provider).RunAsync();

            Assert.False(result.Partial);
            Assert.Equal(500, result.Tables.Count);
            Assert.Equal(TableRanker.MaximumChosen, result.Tables.Count(t => t.Chosen));
            AnalysedTable Table(string name) => result.Tables.Single(t => t.Name == name);
            foreach (var name in new[] { "Customers", "Products", "Invoices", "Payments", "Orders", "OrderLines", "Shipments" })
                Assert.True(Table(name).Chosen, name);
            Assert.Equal("Looks like a backup or copy", Table("Invoices_bak").LeftOut);
            Assert.DoesNotContain(result.Tables, t => t.Problem is not null);
            Assert.Equal(new DateOnly(2026, 6, 14), Table("Invoices").Newest);
            Assert.Equal(["StatusId"], Table("Invoices").StatusColumns);
            Assert.Equal(["Status"], Table("Orders").StatusColumns);

            var links = result.Links.Select(l => $"{l.FromTable}.{l.FromColumn}>{l.ToTable}{(l.Inferred ? "?" : "")}").Order().ToList();
            Assert.Equal(
                new[]
                {
                    "Invoices.CustomerId>Customers?", "OrderLines.OrderId>Orders?", "OrderLines.ProductId>Products?",
                    "Orders.cust_id>Customers?", "Payments.InvoiceId>Invoices",
                }.Order(),
                links);
            LargeDatabaseTests.AssertUsedAboveOld(result);
            Assert.Equal(["cust_id"], result.Links.Where(l => l.Doubtful).Select(l => l.FromColumn));

            var saved = JsonSerializer.Serialize(result);
            Assert.DoesNotContain("CANCELLED", saved);
            Assert.DoesNotContain("Customer 1", saved);
        });
    }
}

public sealed class ServerGuardTests
{
    private static CompiledQuery Query(string sql, string? schema) => new(
        new SqlQuery(sql, new Dictionary<string, object> { ["@p0"] = 1 }),
        new HashSet<(string?, string)> { (schema, "T") }, new HashSet<string> { "public", "T", "a", "x", "s" });

    private static void Postgres(string sql) => QueryGuard.Check(Query(sql, "public"), new PostgresDialect());
    private static void MySql(string sql) => QueryGuard.Check(Query(sql, null), new MySqlSqlDialect());

    [Fact]
    public void Each_accepts_a_plain_limited_select()
    {
        Postgres("SELECT COUNT(*) AS \"x\" FROM \"public\".\"T\" AS \"s\" WHERE \"s\".\"a\" > $1 LIMIT 10");
        MySql("SELECT COUNT(*) AS `x` FROM `T` AS `s` WHERE `s`.`a` > @p0 LIMIT 10");
    }

    [Theory]
    [InlineData("SELECT a FROM public.\"T\" LIMIT 10; DELETE FROM public.\"T\"")]
    [InlineData("DELETE FROM public.\"T\"")]
    [InlineData("UPDATE public.\"T\" SET a = 1")]
    [InlineData("INSERT INTO public.\"T\" (a) VALUES (1)")]
    [InlineData("SELECT a INTO x FROM public.\"T\" LIMIT 10")]
    [InlineData("WITH x AS (DELETE FROM public.\"T\" RETURNING a) SELECT a FROM x LIMIT 10")]
    [InlineData("SELECT a FROM public.\"T\"")]
    [InlineData("SELECT a FROM public.\"T\" LIMIT 1000000")]
    [InlineData("SELECT a FROM public.\"T\" LIMIT 10 OFFSET 5")]
    [InlineData("SELECT a FROM public.\"T\" LIMIT 10 FOR UPDATE")]
    [InlineData("SELECT a FROM public.\"T\" UNION SELECT a FROM public.\"T\" LIMIT 10")]
    [InlineData("SELECT a FROM public.\"Secret\" LIMIT 10")]
    [InlineData("SELECT a FROM \"T\" LIMIT 10")]
    [InlineData("SELECT password FROM public.\"T\" LIMIT 10")]
    [InlineData("SELECT * FROM public.\"T\" LIMIT 10")]
    [InlineData("SELECT pg_sleep(100) FROM public.\"T\" LIMIT 10")]
    [InlineData("SELECT set_config('a', 'b', false) FROM public.\"T\" LIMIT 10")]
    [InlineData("SELECT pg_read_file('x') FROM public.\"T\" LIMIT 10")]
    [InlineData("SELECT other.sum(a) FROM public.\"T\" LIMIT 10")]
    [InlineData("SELECT a FROM public.\"T\" WHERE a IN (SELECT a FROM public.\"T\") LIMIT 10")]
    [InlineData("SELECT a FROM public.\"T\" WHERE a ~ 'x' LIMIT 10")]
    [InlineData("SELECT CAST(a AS regclass) FROM public.\"T\" LIMIT 10")]
    [InlineData("SELECT a FROM public.\"T\" /* hidden */ LIMIT 10")]
    [InlineData("SELECT a FROM public.\"T\" LIMIT 10 -- tail")]
    [InlineData("this is not sql")]
    public void PostgreSql_rejects(string sql) => Assert.Throws<QueryRejectedException>(() => Postgres(sql));

    [Theory]
    [InlineData("SELECT a FROM T LIMIT 10; DELETE FROM T")]
    [InlineData("DELETE FROM T")]
    [InlineData("SELECT a INTO OUTFILE '/tmp/x' FROM T LIMIT 10")]
    [InlineData("SELECT a FROM T")]
    [InlineData("SELECT a FROM T LIMIT 1000000")]
    [InlineData("SELECT a FROM T LIMIT 10 FOR UPDATE")]
    [InlineData("SELECT a FROM Secret LIMIT 10")]
    [InlineData("SELECT a FROM mysql.T LIMIT 10")]
    [InlineData("SELECT SLEEP(100) FROM T LIMIT 10")]
    [InlineData("SELECT LOAD_FILE('x') FROM T LIMIT 10")]
    [InlineData("SELECT BENCHMARK(1000000, 1) FROM T LIMIT 10")]
    [InlineData("SELECT @@version FROM T LIMIT 10")]
    [InlineData("SELECT /*! SLEEP(5), */ a FROM T LIMIT 10")]
    [InlineData("SELECT a FROM T LIMIT 10 # tail")]
    [InlineData("SELECT a FROM T LIMIT 10 -- tail")]
    public void MySql_rejects(string sql) => Assert.Throws<QueryRejectedException>(() => MySql(sql));

    [Fact]
    public void Grants_are_judged()
    {
        Assert.Empty(MySqlProvider.Judge(
            ["GRANT USAGE ON *.* TO `r`@`%` IDENTIFIED BY PASSWORD '*AB'", "GRANT SELECT (`a`, `b`), SHOW VIEW ON `db`.`t` TO `r`@`%`"]).Reasons);
        Assert.True(MySqlProvider.Judge(["GRANT ALL PRIVILEGES ON *.* TO `r`@`%`"]).IsAdministrator);
        Assert.Equal(["db.t: UPDATE"], MySqlProvider.Judge(["GRANT SELECT, UPDATE (`a`, `b`) ON `db`.`t` TO `r`@`%`"]).Reasons);
    }
}

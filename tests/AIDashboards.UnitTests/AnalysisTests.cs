using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIDashboards.Core;
using AIDashboards.Data;
using AIDashboards.Db;
using AIDashboards.Db.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit.Abstractions;

namespace AIDashboards.UnitTests;

internal static class Make
{
    public static ColumnDetail Id(string name = "Id") => new(name, "int", ColumnKind.Number, 4, true);
    public static ColumnDetail Int(string name) => new(name, "int", ColumnKind.Number, 4);
    public static ColumnDetail Text(string name, int length = 20) => new(name, "varchar", ColumnKind.Text, length);
    public static ColumnDetail Day(string name) => new(name, "date", ColumnKind.Date, 3);

    public static TableDetail Table(string name, long? rows = 100, params ColumnDetail[] columns) =>
        new(name, "dbo", name, columns.Length > 0 ? columns : [Id()], rows);
}

public sealed class TableRankerTests
{
    [Theory]
    [InlineData("Invoices_bak", true)]
    [InlineData("Orders_old", true)]
    [InlineData("Orders_20240131", true)]
    [InlineData("tmp_import", true)]
    [InlineData("ErrorLog", true)]
    [InlineData("audit_trail", true)]
    [InlineData("Catalog", false)]
    [InlineData("Logistics", false)]
    [InlineData("OrderHistory", false)]
    [InlineData("Threshold", false)]
    public void Leaves_out_copies_logs_and_temporary_tables(string name, bool leftOut) =>
        Assert.Equal(leftOut, TableRanker.WhyLeftOut(Make.Table(name)) is not null);

    [Fact]
    public void Leaves_out_empty_tables() => Assert.Equal("Empty", TableRanker.WhyLeftOut(Make.Table("Invoices", 0)));

    [Fact]
    public void A_used_table_with_an_unclear_name_ranks_above_an_old_one_with_a_good_name()
    {
        ColumnDetail[] columns = [Make.Id(), Make.Day("d"), Make.Int("n")];
        var used = TableRanker.Score(Make.Table("VBAK", 100, columns), 0, 0, TableUse.Recent);
        var old = TableRanker.Score(Make.Table("Invoices", 100, columns), 1, 1, TableUse.Old);
        var unknown = TableRanker.Score(Make.Table("Invoices", 100, columns), 1, 1);
        Assert.True(used > old, $"{used} {old}");
        Assert.True(unknown > old);
        Assert.Equal(unknown, TableRanker.Score(Make.Table("tblRechnungen", 100, columns), 1, 1));
    }

    [Fact]
    public void A_header_and_what_many_point_to_rank_higher() =>
        Assert.True(TableRanker.Score(Make.Table("a"), 1, 1) > TableRanker.Score(Make.Table("a"), 0, 2) &&
                    TableRanker.Score(Make.Table("a"), 4, 0) > TableRanker.Score(Make.Table("a"), 1, 0));

    [Fact]
    public void Use_is_compared_within_the_database_and_customers_of_new_orders_are_in_use()
    {
        // A copy from 2019, with one table that something still writes to.
        var newest = new Dictionary<string, DateOnly>
        {
            ["Heartbeat"] = new(2026, 12, 1), ["Orders"] = new(2019, 5, 1), ["Payments"] = new(2019, 4, 20), ["Returns"] = new(2018, 9, 1),
            ["Customers"] = new(2012, 1, 1), ["OldOrders"] = new(2011, 1, 1), ["Products"] = new(2010, 1, 1),
        };
        var use = TableRanker.Use(newest, new HashSet<(string, string)>
        {
            ("Orders", "Customers"), ("OldLines", "OldOrders"), ("Lines", "Products"), ("OldLines", "Products"),
        });
        Assert.Equal((TableUse.Recent, TableUse.Recent, TableUse.ThisYear), (use["Orders"], use["Payments"], use["Returns"]));
        Assert.Equal((TableUse.Unknown, TableUse.Unknown, TableUse.Old), (use["Customers"], use["Products"], use["OldOrders"]));
        Assert.Empty(TableRanker.Use(new Dictionary<string, DateOnly>(), new HashSet<(string, string)>()));
    }
}

public sealed class LinkFinderTests
{
    private static List<string> Find(params TableDetail[] tables) => LinkFinder.Candidates(tables, tables, [])
        .Select(c => $"{c.From.Name}.{c.Column}>{c.To.Name}.{c.Key}").ToList();

    [Theory]
    [InlineData("CustomerId", "Customers")]
    [InlineData("customer_id", "tbl_Customers")]
    [InlineData("cust_id", "Customers")]
    [InlineData("CategoryId", "Categories")]
    public void Matches_a_column_to_a_table_by_name(string column, string table) =>
        Assert.Equal([$"Sales.{column}>{table}.Id"],
            Find(Make.Table("Sales", 10, Make.Id("SaleNo"), Make.Int(column)), Make.Table(table)));

    [Fact]
    public void Matches_a_key_with_the_same_name() =>
        Assert.Equal(["Lines.InvoiceRef>Headers.InvoiceRef"],
            Find(Make.Table("Lines", 10, Make.Id(), Make.Int("InvoiceRef")), Make.Table("Headers", 10, Make.Id("InvoiceRef"))));

    [Theory]
    [InlineData("CustomerId", "Customers", true)]
    [InlineData("OrderStatusId", "OrderStatus", true)]
    [InlineData("OrderStatusId", "OrderStatuses", true)]
    [InlineData("cust_id", "Customers", false)]
    [InlineData("StatusId", "Status", false)]
    [InlineData("category_id", "Categories", false)]
    public void Only_a_full_and_particular_name_is_clear(string column, string table, bool clear)
    {
        var tables = new[] { Make.Table("Sales", 10, Make.Id("SaleNo"), Make.Int(column)), Make.Table(table) };
        Assert.Equal(clear, Assert.Single(LinkFinder.Candidates(tables, tables, [])).Clear);
    }

    [Fact]
    public void A_shared_word_as_the_key_itself_is_not_clear()
    {
        var tables = new[] { Make.Table("Lines", 10, Make.Id(), Make.Int("StatusId")), Make.Table("Stages", 10, Make.Id("StatusId")) };
        Assert.False(Assert.Single(LinkFinder.Candidates(tables, tables, [])).Clear);
    }

    [Fact]
    public void Does_not_guess_between_two_tables() => Assert.Empty(Find(
        Make.Table("Sales", 10, Make.Id(), Make.Int("cust_id")), Make.Table("Customers"), Make.Table("CustomerGroups")));

    [Fact]
    public void Does_not_link_text_to_a_number_key() => Assert.Empty(Find(
        Make.Table("Sales", 10, Make.Id(), Make.Text("CustomerId")), Make.Table("Customers")));
}

public sealed class TopicTableTests
{
    private static readonly IReadOnlySet<string> None = new HashSet<string>();

    private static List<string> Named(string name, int count) => Enumerable.Range(1, count).Select(i => $"{name}{i}").ToList();

    [Fact]
    public void Main_tables_come_first_and_then_the_nearest()
    {
        (string, string)[] links = [("Orders", "Customers"), ("Orders", "Dead"), ("Lines", "Products"), ("Products", "Groups"),
            ("Groups", "Owners"), ("Owners", "Far")];
        HashSet<string> usable = ["Orders", "Customers", "Lines", "Products", "Groups", "Owners", "Far"];
        HashSet<string> Choose(int maximum) => TopicTables.Choose([["Orders", "Lines"], ["Stock"]], None, links, usable, _ => 0, 3, maximum);

        Assert.Equal(["Lines", "Orders", "Stock"], Choose(3).Order());
        Assert.Equal(["Customers", "Lines", "Orders", "Products", "Stock"], Choose(5).Order());
        // Three links away and no further, and not to a table that was left out.
        Assert.Equal(["Customers", "Groups", "Lines", "Orders", "Owners", "Products", "Stock"], Choose(60).Order());
    }

    [Fact]
    public void Each_topic_has_a_limit_and_so_have_all_together()
    {
        var links = Named("Linked", 40).Select(t => ("Big1", t)).ToList();
        var usable = Named("Linked", 40).ToHashSet();
        Assert.Equal(TopicTables.MaximumPerTopic, TopicTables.Choose([Named("Big", 40)], None, [], usable, _ => 0, 3).Count);

        // The best linked ones fill what is left of the topic.
        var chosen = TopicTables.Choose([["Big1"]], None, links, usable, t => t == "Linked40" ? 1 : 0, 3);
        Assert.Equal(TopicTables.MaximumPerTopic, chosen.Count);
        Assert.Contains("Linked40", chosen);

        // Ten large topics share the places, and what was added by hand is kept even beyond them.
        var topics = Enumerable.Range(1, 10).Select(i => (IReadOnlyList<string>)Named($"T{i}_", 40)).ToList();
        var shared = TopicTables.Choose(topics, new HashSet<string> { "Mine" }, [], usable, _ => 0, 3);
        Assert.Equal(TableRanker.MaximumChosen, shared.Count);
        Assert.Contains("Mine", shared);
        Assert.All(Enumerable.Range(1, 10), i => Assert.InRange(shared.Count(t => t.StartsWith($"T{i}_")), 5, 6));
        Assert.Equal(70, TopicTables.Choose(topics, Named("Mine", 70).ToHashSet(), [], usable, _ => 0, 3).Count);
    }
}

public sealed class StrongLinkTests
{
    [SqlServerFact]
    public async Task Only_a_guess_that_can_hardly_be_wrong_is_used_without_asking()
    {
        using var db = new SqlServerDatabase(withSample: false);
        db.Sql("""
            CREATE TABLE Customers (Id int IDENTITY PRIMARY KEY, Name varchar(20));
            CREATE TABLE Suppliers (Id int IDENTITY PRIMARY KEY, Name varchar(20));
            CREATE TABLE Warehouses (Id int IDENTITY PRIMARY KEY, Name varchar(20));
            CREATE TABLE Drivers (Id int IDENTITY PRIMARY KEY, Name varchar(20));
            -- The status of orders. Invoices have another one, whose numbers also exist here.
            CREATE TABLE Status (Id int IDENTITY PRIMARY KEY, Name varchar(20));
            CREATE TABLE Invoices (Id int IDENTITY PRIMARY KEY, CustomerId int, StatusId int, WarehouseId int, SupplierId int, DriverId int, InvoiceDate date);
            WITH n AS (SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects) SELECT i INTO #n FROM n;
            INSERT INTO Customers SELECT CONCAT('c', i) FROM #n WHERE i <= 50;
            INSERT INTO Suppliers SELECT CONCAT('s', i) FROM #n WHERE i <= 50;
            INSERT INTO Drivers SELECT CONCAT('d', i) FROM #n WHERE i <= 50;
            INSERT INTO Warehouses SELECT CONCAT('w', i) FROM #n WHERE i <= 3;
            INSERT INTO Status SELECT CONCAT('x', i) FROM #n WHERE i <= 5;
            -- 3% of the suppliers, and 10% of the drivers, are not there.
            INSERT INTO Invoices SELECT i % 50 + 1, i % 5 + 1, i % 3 + 1, IIF(i <= 6, 900, i % 50 + 1), IIF(i <= 20, 900, i % 50 + 1), '2026-06-01' FROM #n;
            """);

        var links = (await new SchemaAnalyser(new SqlServerProvider(db.Settings())).RunAsync()).Links.ToDictionary(l => l.FromColumn);

        Assert.Equal(["CustomerId", "StatusId", "SupplierId", "WarehouseId"], links.Keys.Order());
        Assert.Equal(["CustomerId"], links.Values.Where(l => l.Strong).Select(l => l.FromColumn));
        Assert.Equal((100, 97), (links["StatusId"].MatchPercent, links["SupplierId"].MatchPercent));
        // It is still known after it is saved, and one saved before there were strong ones is asked about.
        var saved = JsonSerializer.Serialize(links["CustomerId"]);
        Assert.False(JsonSerializer.Deserialize<Link>(saved)!.Doubtful);
        Assert.True(JsonSerializer.Deserialize<Link>("""{"FromTable":"a","FromColumn":"b","ToTable":"c","ToColumn":"d","Inferred":true,"MatchPercent":100}""")!.Doubtful);
    }
}

public sealed class AnalyserLimitTests
{
    /// <summary>Answers the catalog at once, then takes too long over every query.</summary>
    private sealed class SlowProvider : IAnalysisProvider
    {
        public ISqlDialect Dialect { get; } = new SqlServerDialect();
        public Task<SchemaCatalog> ReadCatalogAsync(CancellationToken cancel = default) => Task.FromResult(new SchemaCatalog([]));
        public Task<DatabaseStructure> ReadStructureAsync(CancellationToken cancel = default) => Task.FromResult(
            new DatabaseStructure([Make.Table("Orders", 10, Make.Id(), Make.Day("OrderDate"))], []));

        public async Task<RawRows> ExecuteAsync(GuardedQuery query, TimeSpan timeout, CancellationToken cancel = default)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), cancel);
            throw new InvalidOperationException("Should have been cancelled.");
        }
    }

    [Fact]
    public async Task The_time_limit_gives_a_partial_result()
    {
        var result = await new SchemaAnalyser(new SlowProvider()) { TotalLimit = TimeSpan.FromMilliseconds(200) }.RunAsync();
        Assert.True(result.Partial);
        Assert.Single(result.Tables);
    }

    [Fact]
    public async Task Cancelling_gives_nothing()
    {
        using var cancel = new CancellationTokenSource(200);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new SchemaAnalyser(new SlowProvider()).RunAsync(cancel: cancel.Token));
    }
}

public sealed class LargeDatabaseTests(ITestOutputHelper output)
{
    internal const string Business = """
        CREATE TABLE Customers (Id int IDENTITY PRIMARY KEY, Name nvarchar(100), CreatedDate date);
        CREATE TABLE Products (Id int IDENTITY PRIMARY KEY, Name nvarchar(100), UnitCode varchar(5));
        CREATE TABLE Invoices (Id int IDENTITY PRIMARY KEY, CustomerId int, InvoiceDate date, StatusId tinyint, Total decimal(12,2));
        CREATE TABLE Payments (Id int IDENTITY PRIMARY KEY, InvoiceId int REFERENCES Invoices(Id), Amount decimal(12,2), PaidDate date);
        CREATE TABLE Orders (Id int IDENTITY PRIMARY KEY, cust_id int, OrderDate datetime2, Status varchar(10));
        CREATE TABLE OrderLines (Id int IDENTITY PRIMARY KEY, OrderId int, ProductId int, Qty int);
        CREATE TABLE Shipments (Id int IDENTITY PRIMARY KEY, OrderId int, ShippedDate date);
        CREATE TABLE Invoices_bak (Id int PRIMARY KEY, CustomerId int);
        CREATE TABLE ErrorLog (Id int IDENTITY PRIMARY KEY, At datetime2);
        CREATE TABLE Refunds (Id int PRIMARY KEY, InvoiceId int);

        WITH n AS (SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_objects)
        SELECT i INTO #n FROM n;
        INSERT INTO Customers (Name, CreatedDate) SELECT CONCAT('Customer ', i), DATEADD(day, -i, '2026-06-15') FROM #n WHERE i <= 40;
        INSERT INTO Products (Name, UnitCode) SELECT CONCAT('Product ', i), IIF(i % 2 = 0, 'EA', 'BOX') FROM #n WHERE i <= 30;
        INSERT INTO Invoices (CustomerId, InvoiceDate, StatusId, Total) SELECT i % 40 + 1, DATEADD(day, -i, '2026-06-15'), i % 4, i * 10 FROM #n;
        INSERT INTO Payments (InvoiceId, Amount, PaidDate) SELECT i, 5, '2026-06-01' FROM #n;
        INSERT INTO Orders (cust_id, OrderDate, Status) SELECT i % 40 + 1, DATEADD(day, -i, '2026-06-15'), CHOOSE(i % 3 + 1, 'NEW', 'DONE', 'CANCELLED') FROM #n;
        INSERT INTO OrderLines (OrderId, ProductId, Qty) SELECT i, i % 30 + 1, i FROM #n;
        -- These order numbers do not exist, so no link may be claimed.
        INSERT INTO Shipments (OrderId, ShippedDate) SELECT i + 100000, '2026-06-01' FROM #n;
        INSERT INTO Invoices_bak SELECT Id, CustomerId FROM Invoices;
        INSERT INTO ErrorLog (At) SELECT SYSDATETIME() FROM #n;
        """;

    /// <summary>The filler tables were last used in 2020.</summary>
    internal static void AssertUsedAboveOld(AnalysisResult result)
    {
        var old = result.Tables.Where(t => t.Name.StartsWith("tbl_", StringComparison.Ordinal)).ToList();
        Assert.All(old, t => Assert.Equal(new DateOnly(2020, 1, 3), t.Newest));
        Assert.All(new[] { "Customers", "Products", "Invoices", "Payments", "Orders", "OrderLines", "Shipments" },
            n => Assert.True(result.Tables.Single(t => t.Name == n).Score > old.Max(t => t.Score), n));
    }

    [SqlServerFact]
    public async Task A_500_table_database_is_studied_within_the_limits()
    {
        using var db = new SqlServerDatabase(withSample: false);
        db.Sql(Business);
        var filler = new StringBuilder();
        for (var i = 1; i <= 490; i++)
        {
            filler.Append($"CREATE TABLE tbl_{i:000} (Id int IDENTITY PRIMARY KEY, SomeDate date, Code tinyint);");
            filler.Append($"INSERT INTO tbl_{i:000} (SomeDate, Code) VALUES ('2020-01-01', 1), ('2020-01-02', 1), ('2020-01-03', 1);");
        }
        db.Sql(filler.ToString());

        var login = $"aidash_test_{Guid.NewGuid():N}";
        var password = "T1!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) + "a";
        var script = SqlServerAccess.ReaderScript(db.Name, login).Replace(SqlServerAccess.PasswordPlaceholder, password);
        try
        {
            foreach (var batch in script.ReplaceLineEndings("\n").Split("\nGO\n")) db.Sql(batch, database: "master");
            var provider = new SqlServerProvider(db.Settings(login, password));

            var timer = Stopwatch.StartNew();
            var check = await SqlServerAccess.CheckAsync(provider);
            output.WriteLine($"Write check: {timer.ElapsedMilliseconds} ms");
            Assert.Empty(check.Reasons);

            timer.Restart();
            var result = await new SchemaAnalyser(provider).RunAsync();
            output.WriteLine($"Analysis: {timer.ElapsedMilliseconds} ms");

            Assert.False(result.Partial);
            Assert.True(timer.Elapsed < TimeSpan.FromMinutes(1));
            Assert.Equal(500, result.Tables.Count);
            Assert.Equal(TableRanker.MaximumChosen, result.Tables.Count(t => t.Chosen));
            AnalysedTable Table(string name) => result.Tables.Single(t => t.Name == name);
            foreach (var name in new[] { "Customers", "Products", "Invoices", "Payments", "Orders", "OrderLines", "Shipments" })
                Assert.True(Table(name).Chosen, name);
            Assert.Equal("Looks like a backup or copy", Table("Invoices_bak").LeftOut);
            Assert.Equal("Looks like a log", Table("ErrorLog").LeftOut);
            Assert.Equal("Empty", Table("Refunds").LeftOut);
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
            AssertUsedAboveOld(result);
            // Only the short name leaves a doubt.
            Assert.Equal(["cust_id"], result.Links.Where(l => l.Doubtful).Select(l => l.FromColumn));

            // The saved result must hold no values from the data.
            var saved = JsonSerializer.Serialize(result);
            Assert.DoesNotContain("CANCELLED", saved);
            Assert.DoesNotContain("Customer 1", saved);

            var again = await new SchemaAnalyser(provider).RunAsync(
                new TableChoices(new HashSet<string> { "Invoices_bak" }, new HashSet<string> { "Products" }));
            Assert.True(again.Tables.Single(t => t.Name == "Invoices_bak").Chosen);
            Assert.False(again.Tables.Single(t => t.Name == "Products").Chosen);
            Assert.Equal(result.Fingerprint, again.Fingerprint);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            db.Sql($"IF USER_ID('{login}') IS NOT NULL DROP USER [{login}]");
            db.Sql($"IF SUSER_ID('{login}') IS NOT NULL DROP LOGIN [{login}]", database: "master");
        }
    }
}

public sealed class AppDatabaseUpgradeTests
{
    private static AppDbContext Open(string file) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={file};Pooling=False").Options);

    [Fact]
    public async Task A_new_database_is_created()
    {
        var file = Path.Combine(Path.GetTempPath(), $"aid-app-{Guid.NewGuid():N}.db");
        try
        {
            await using var db = Open(file);
            await AppDatabase.UpgradeAsync(db);
            await AppDatabase.UpgradeAsync(db);
            Assert.Empty(await db.Snapshots.ToListAsync());
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task A_database_from_before_migrations_keeps_its_data()
    {
        var file = Path.Combine(Path.GetTempPath(), $"aid-app-{Guid.NewGuid():N}.db");
        try
        {
            await using (var old = Open(file))
            {
                // The first release made these tables with no migration history.
                await old.GetService<IMigrator>().MigrateAsync("InitialCreate");
                await old.Database.ExecuteSqlRawAsync("DROP TABLE __EFMigrationsHistory");
                await old.Database.ExecuteSqlRawAsync("INSERT INTO Users (Id, PasswordHash) VALUES (1, 'kept')");
                await old.Database.ExecuteSqlRawAsync(
                    "INSERT INTO Connections (Id, Name, DbType, ProtectedSettings, FinancialYearStartMonth) VALUES (1, 'Sample', 'sqlite', 'x', 1)");
            }

            await using var db = Open(file);
            await AppDatabase.UpgradeAsync(db);

            Assert.Equal("kept", (await db.Users.SingleAsync()).PasswordHash);
            var connection = await db.Connections.SingleAsync();
            Assert.Equal("", connection.TimeZone);
            Assert.False(connection.CanWrite);
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());

            // The old database was copied before it was changed.
            var copy = Assert.Single(Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(file) + ".before-upgrade-*"));
            await using (var before = Open(copy))
                Assert.Equal("kept", (await before.Database.SqlQuery<string>($"SELECT PasswordHash AS Value FROM Users").ToListAsync()).Single());
            await AppDatabase.UpgradeAsync(db);
            Assert.Single(Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(file) + ".before-upgrade-*"));
            File.Delete(copy);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }
}

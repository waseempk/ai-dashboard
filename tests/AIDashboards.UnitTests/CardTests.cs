using AIDashboards.Core;
using AIDashboards.Db;
using AIDashboards.Db.Sqlite;
using Microsoft.Data.Sqlite;

namespace AIDashboards.UnitTests;

public sealed class SampleDatabase : IDisposable
{
    public static readonly DateOnly Today = new(2026, 6, 15);
    public string File { get; } = Path.Combine(Path.GetTempPath(), $"aid-test-{Guid.NewGuid():N}.db");
    public SqliteProvider Provider { get; }
    public QueryContext Context { get; } = new(Today);

    public SampleDatabase()
    {
        SampleData.Create(File, Today);
        Provider = new SqliteProvider(File);
    }

    public CardDefinition Card(string title) => SampleData.Cards().Single(c => c.Title == title);

    public Task<CardResult> Run(CardDefinition card) => new CardRunner(Provider).RunAsync(card, Context);

    /// <summary>The independent check: SQL written by hand, not by the compiler.</summary>
    public List<object[]> Sql(string sql, bool write = false)
    {
        using var connection = new SqliteConnection(
            $"Data Source={File};Pooling=False;Mode={(write ? "ReadWrite" : "ReadOnly")}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@today", Today.ToString("yyyy-MM-dd"));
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

    public void Dispose() => System.IO.File.Delete(File);
}

public sealed class SampleNumbersTests(SampleDatabase db) : IClassFixture<SampleDatabase>
{
    private const string Balance = """
        WITH b AS (
            SELECT i.CurrencyCode AS currency, i.InvoiceNo AS no, i.DueDate AS due,
                   ROUND(i.InvoiceTotal
                     - COALESCE((SELECT SUM(Amount) FROM Payments p WHERE p.InvoiceId = i.Id AND p.IsVoided = 0), 0)
                     - COALESCE((SELECT SUM(Amount) FROM CreditNotes n WHERE n.InvoiceId = i.Id), 0), 2) AS balance
            FROM Invoices i JOIN Customers c ON c.Id = i.CustomerId
            WHERE i.DueDate < @today AND i.StatusId NOT IN (1, 5) AND i.IsDeleted = 0 AND c.IsTest = 0)
        """;

    private sealed class Counting(IDatabaseProvider inner) : IDatabaseProvider
    {
        public int Catalogs { get; private set; }
        public ISqlDialect Dialect => inner.Dialect;

        public Task<SchemaCatalog> ReadCatalogAsync(CancellationToken cancel = default)
        {
            Catalogs++;
            return inner.ReadCatalogAsync(cancel);
        }

        public Task<RawRows> ExecuteAsync(GuardedQuery query, TimeSpan timeout, CancellationToken cancel = default) =>
            inner.ExecuteAsync(query, timeout, cancel);
    }

    [Fact]
    public async Task One_runner_reads_the_tables_once_for_all_its_cards()
    {
        var provider = new Counting(db.Provider);
        var runner = new CardRunner(provider);
        foreach (var card in SampleData.Cards()) await runner.RunAsync(card, db.Context);
        Assert.Equal(1, provider.Catalogs);
    }

    [Fact]
    public async Task Unpaid_invoices_match_hand_written_sql_per_currency()
    {
        var result = await db.Run(db.Card("Unpaid invoices"));
        var expected = db.Sql(Balance + " SELECT currency, COUNT(*), SUM(balance) FROM b WHERE balance > 0 GROUP BY currency ORDER BY currency");

        Assert.Equal(2, expected.Count);
        Assert.Equal(expected.Select(r => ((string)r[0], (long)r[1], Math.Round(Convert.ToDecimal(r[2]), 2))),
            result.Summary.Select(s => (s.Currency!, s.Count, s.Measures["owed"]!.Value)));
    }

    [Fact]
    public async Task Part_paid_voided_and_credited_invoices_are_handled()
    {
        var rows = (await new CardRunner(db.Provider).RowsAsync(db.Card("Unpaid invoices"), db.Context)).Rows;
        var balances = rows.ToDictionary(r => (string)r[0]!, r => Convert.ToDouble(r[3]));
        var numbers = db.Sql("SELECT InvoiceNo FROM Invoices WHERE InvoiceTotal IN (1000, 640, 450, 800, 0.3, 5000, 7000, 9000, 12345) ORDER BY Id")
            .Select(r => (string)r[0]).ToList();
        var special = db.Sql("SELECT InvoiceNo, InvoiceTotal, StatusId, IsDeleted, CustomerId FROM Invoices WHERE Id > (SELECT COUNT(*) FROM Invoices) - 9 ORDER BY Id");
        string No(int index) => (string)special[index][0];

        Assert.NotEmpty(numbers);
        Assert.Equal(500, balances[No(0)]);          // two part payments
        Assert.Equal(640, balances[No(1)]);          // payment was voided
        Assert.DoesNotContain(No(2), balances.Keys); // fully credited
        Assert.Equal(679.5, balances[No(3)]);        // part credited
        Assert.DoesNotContain(No(4), balances.Keys); // 0.1 + 0.2 pays 0.3
        for (var i = 5; i < 9; i++) Assert.DoesNotContain(No(i), balances.Keys); // cancelled, draft, deleted, test
    }

    [Theory]
    [InlineData("Late shipments", "SELECT COUNT(*) FROM Shipments WHERE ShippedDate IS NULL AND CancelledDate IS NULL AND PromisedDate < @today")]
    [InlineData("Pending orders", "SELECT COUNT(*) FROM Orders WHERE Status IN ('NEW','PICKING')")]
    [InlineData("Low stock", "SELECT COUNT(*) FROM Products WHERE StockQty < ReorderLevel AND IsDiscontinued = 0")]
    public async Task Counts_match_hand_written_sql(string title, string sql)
    {
        var result = await db.Run(db.Card(title));
        Assert.True(result.ItemCount > 0);
        Assert.Equal((long)db.Sql(sql)[0][0], result.ItemCount);
    }

    [Fact]
    public async Task Monthly_sales_match_hand_written_sql()
    {
        var result = await db.Run(db.Card("Monthly sales"));
        var expected = db.Sql("""
            SELECT i.CurrencyCode, strftime('%Y-%m', i.InvoiceDate), ROUND(SUM(i.InvoiceTotal), 2)
            FROM Invoices i JOIN Customers c ON c.Id = i.CustomerId
            WHERE i.StatusId NOT IN (1,5) AND i.IsDeleted = 0 AND c.IsTest = 0
              AND i.InvoiceDate >= date(@today, 'start of month', '-11 months') AND i.InvoiceDate <= @today
            GROUP BY 1, 2 ORDER BY 1, 2
            """);
        Assert.Equal(
            expected.Select(r => ((string)r[0], (string)r[1], Math.Round(Convert.ToDecimal(r[2]), 2))),
            result.Series.OrderBy(p => p.Currency).ThenBy(p => p.Label).Select(p => (p.Currency!, p.Label, Math.Round(p.Value, 2))));
    }

    [Fact]
    public async Task Top_customers_is_five_per_currency_and_largest_first()
    {
        var result = await db.Run(db.Card("Top customers"));
        foreach (var currency in result.Series.GroupBy(p => p.Currency))
        {
            Assert.InRange(currency.Count(), 1, 5);
            Assert.Equal(currency.Select(p => p.Value).OrderDescending(), currency.Select(p => p.Value));
        }
        Assert.Equal(2, result.Series.Select(p => p.Currency).Distinct().Count());
    }

    [Fact]
    public async Task Every_ready_made_card_is_valid_and_has_a_readable_rule()
    {
        var catalog = await db.Provider.ReadCatalogAsync();
        foreach (var card in SampleData.Cards())
        {
            Assert.Empty(CardValidator.Validate(card, catalog));
            Assert.EndsWith(".", RuleText.Build(card, SampleData.Labels));
            Assert.Equal(card.ToJson(), CardDefinition.Parse(card.ToJson()).ToJson());
        }
        Assert.Contains("\"Draft\" or \"Cancelled\"", RuleText.Build(db.Card("Unpaid invoices"), SampleData.Labels));
        Assert.Contains("the customer is not marked as test", RuleText.Build(db.Card("Unpaid invoices"), SampleData.Labels));
    }

    [Fact]
    public async Task The_provider_cannot_write()
    {
        var attack = new SqlQuery("DELETE FROM Invoices", new Dictionary<string, object>());
        // The guard refuses it, and the connection itself is read-only.
        Assert.Throws<QueryRejectedException>(() => QueryGuard.Check(
            new CompiledQuery(attack, new HashSet<(string?, string)> { (null, "Invoices") }, new HashSet<string>()),
            db.Provider.Dialect));
        Assert.Throws<SqliteException>(() => db.Sql("DELETE FROM Invoices"));
        await db.Run(db.Card("Low stock"));
    }
}

public sealed class BrokenSchemaTests
{
    [Fact]
    public async Task A_renamed_column_stops_the_card_and_shows_no_value()
    {
        using var db = new SampleDatabase();
        db.Sql("ALTER TABLE Invoices RENAME COLUMN DueDate TO PayBy", write: true);

        var error = await Assert.ThrowsAsync<CardInvalidException>(() => db.Run(db.Card("Unpaid invoices")));
        Assert.Contains("DueDate", error.Message);
    }
}

public sealed class QueryGuardTests
{
    private static readonly SqliteDialect Dialect = new();

    private static GuardedQuery Check(string sql) => QueryGuard.Check(
        new CompiledQuery(new SqlQuery(sql, new Dictionary<string, object>()),
            new HashSet<(string?, string)> { (null, "T") }, new HashSet<string> { "T", "a", "b", "x", "s", "@p0" }),
        Dialect);

    [Fact]
    public void Accepts_a_plain_limited_select() =>
        Assert.NotNull(Check("""SELECT COUNT(*) AS "x" FROM "T" AS "s" WHERE "s"."a" > @p0 LIMIT 10"""));

    [Theory]
    [InlineData("SELECT a FROM T LIMIT 10; DELETE FROM T")]
    [InlineData("SELECT a FROM T LIMIT 10; SELECT a FROM T LIMIT 10")]
    [InlineData("DELETE FROM T")]
    [InlineData("UPDATE T SET a = 1")]
    [InlineData("INSERT INTO T (a) VALUES (1)")]
    [InlineData("DROP TABLE T")]
    [InlineData("PRAGMA writable_schema = 1")]
    [InlineData("ATTACH DATABASE 'x.db' AS x")]
    [InlineData("SELECT a INTO b FROM T LIMIT 10")]
    [InlineData("WITH x AS (DELETE FROM T RETURNING *) SELECT * FROM x LIMIT 10")]
    [InlineData("WITH x AS (SELECT a FROM T) SELECT a FROM x LIMIT 10")]
    [InlineData("SELECT a FROM T")]
    [InlineData("SELECT a FROM T LIMIT 1000000")]
    [InlineData("SELECT a FROM T LIMIT -1")]
    [InlineData("SELECT a FROM T LIMIT 10 OFFSET 5")]
    [InlineData("SELECT a FROM T UNION SELECT a FROM T LIMIT 10")]
    [InlineData("SELECT a FROM Secret LIMIT 10")]
    [InlineData("SELECT a FROM other.T LIMIT 10")]
    [InlineData("SELECT password FROM T LIMIT 10")]
    [InlineData("SELECT load_extension('x') FROM T LIMIT 10")]
    [InlineData("SELECT randomblob(1000000000) FROM T LIMIT 10")]
    [InlineData("SELECT * FROM T LIMIT 10")]
    [InlineData("SELECT a FROM T WHERE a IN (SELECT a FROM T) LIMIT 10")]
    [InlineData("SELECT a FROM T /* hidden */ LIMIT 10")]
    [InlineData("SELECT a FROM T LIMIT 10 -- tail")]
    [InlineData("SELECT a FROM T /*! INTO OUTFILE 'x' */ LIMIT 10")]
    [InlineData("SELECT a FROM T FOR UPDATE LIMIT 10")]
    [InlineData("SELECT a FROM pragma_table_info('T') LIMIT 10")]
    [InlineData("this is not sql")]
    public void Rejects(string sql) => Assert.Throws<QueryRejectedException>(() => Check(sql));
}

public sealed class DateTokenTests
{
    [Theory]
    [InlineData(2026, 3, 31, 4, "2025-04-01")]
    [InlineData(2026, 4, 1, 4, "2026-04-01")]
    [InlineData(2026, 12, 31, 1, "2026-01-01")]
    public void Financial_year_starts_in_the_chosen_month(int y, int m, int d, int start, string expected) =>
        Assert.Equal(DateOnly.Parse(expected), new DateToken("startOfFinancialYear").Resolve(new DateOnly(y, m, d), start));
}

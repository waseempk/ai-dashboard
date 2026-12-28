using System.Globalization;
using AIDashboards.Core;
using Microsoft.Data.Sqlite;

namespace AIDashboards.Db.Sqlite;

/// <summary>
/// A small made-up business. Dates are relative to today so there is always something late.
/// It deliberately contains the awkward cases: part payments, a voided payment, credit notes,
/// cancelled, draft, deleted and test records, two currencies and a sum that floats badly.
/// </summary>
public static class SampleData
{
    private const string Schema = """
        CREATE TABLE Customers (Id INTEGER PRIMARY KEY, Name TEXT NOT NULL, CreatedDate DATE, IsTest BOOLEAN);
        CREATE TABLE Products (Id INTEGER PRIMARY KEY, Name TEXT NOT NULL, StockQty INTEGER, ReorderLevel INTEGER, IsDiscontinued BOOLEAN);
        CREATE TABLE Orders (Id INTEGER PRIMARY KEY, OrderNo TEXT, CustomerId INTEGER, OrderDate DATE, Status TEXT);
        CREATE TABLE OrderLines (Id INTEGER PRIMARY KEY, OrderId INTEGER, ProductId INTEGER, Quantity INTEGER, UnitPrice DECIMAL);
        CREATE TABLE Shipments (Id INTEGER PRIMARY KEY, ShipmentNo TEXT, OrderId INTEGER, PromisedDate DATE, ShippedDate DATE, CancelledDate DATE);
        CREATE TABLE InvoiceStatus (Id INTEGER PRIMARY KEY, Name TEXT);
        CREATE TABLE Invoices (Id INTEGER PRIMARY KEY, InvoiceNo TEXT, CustomerId INTEGER, InvoiceDate DATE, DueDate DATE,
            InvoiceTotal DECIMAL, CurrencyCode TEXT, StatusId INTEGER, IsDeleted BOOLEAN);
        CREATE TABLE Payments (Id INTEGER PRIMARY KEY, InvoiceId INTEGER, Amount DECIMAL, PaidDate DATE, IsVoided BOOLEAN);
        CREATE TABLE CreditNotes (Id INTEGER PRIMARY KEY, InvoiceId INTEGER, Amount DECIMAL);
        """;

    private static readonly string[] CustomerNames =
    [
        "Harbour Foods", "Blue Kite Traders", "Cedar & Sons", "Northfield Clinic", "Amber Textiles",
        "Riverside Cafe", "Summit Builders", "Olive Grove Market", "Quill Stationers", "Lantern Hotel",
    ];

    private static readonly string[] ProductNames =
    [
        "A4 paper box", "Printer toner", "Desk lamp", "Office chair", "Whiteboard",
        "Stapler", "Cable pack", "Filing cabinet", "Water filter", "Hand soap",
    ];

    public static void Create(string path, DateOnly today)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.Delete(path);

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        using var transaction = connection.BeginTransaction();

        void Run(string sql, params object?[] values)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            for (var i = 0; i < values.Length; i++) command.Parameters.AddWithValue($"@{i}", values[i] ?? DBNull.Value);
            command.ExecuteNonQuery();
        }

        string Day(int offset) => today.AddDays(offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        Run(Schema);
        var random = new Random(42);

        for (var i = 0; i < CustomerNames.Length; i++)
            Run("INSERT INTO Customers VALUES (@0,@1,@2,0)", i + 1, CustomerNames[i], Day(-700 + i * 60));
        Run("INSERT INTO Customers VALUES (99,'Test Customer',@0,1)", Day(-400));

        for (var i = 0; i < ProductNames.Length; i++)
        {
            var reorder = 10 + i;
            // Three products sit below their reorder level.
            var stock = i is 1 or 5 or 8 ? reorder - 4 : reorder + 15 + i;
            Run("INSERT INTO Products VALUES (@0,@1,@2,@3,0)", i + 1, ProductNames[i], stock, reorder);
        }
        Run("INSERT INTO Products VALUES (11,'Fax roll',0,5,1)");

        foreach (var (id, name) in new[] { (1, "Draft"), (2, "Sent"), (3, "Part paid"), (4, "Paid"), (5, "Cancelled") })
            Run("INSERT INTO InvoiceStatus VALUES (@0,@1)", id, name);

        var invoiceId = 0;
        var paymentId = 0;

        void Invoice(int customer, int issued, double total, string currency, int status, bool deleted = false)
        {
            invoiceId++;
            Run("INSERT INTO Invoices VALUES (@0,@1,@2,@3,@4,@5,@6,@7,@8)", invoiceId, $"INV-{1000 + invoiceId}", customer,
                Day(issued), Day(issued + 30), total, currency, status, deleted ? 1 : 0);
        }

        void Pay(double amount, int offset, bool voided = false) =>
            Run("INSERT INTO Payments VALUES (@0,@1,@2,@3,@4)", ++paymentId, invoiceId, amount, Day(offset), voided ? 1 : 0);

        // A year of invoices, mostly paid.
        for (var daysAgo = 360; daysAgo >= 2; daysAgo -= 3)
        {
            var customer = random.Next(1, CustomerNames.Length + 1);
            var total = random.Next(8, 120) * 25.0;
            var currency = customer % 4 == 0 ? "EUR" : "USD";
            var overdueOpen = daysAgo > 30 && random.Next(100) < 9;
            var open = daysAgo <= 30 || overdueOpen;
            Invoice(customer, -daysAgo, total, currency, open ? 2 : 4);
            if (!open) Pay(total, -daysAgo + 20);
        }

        // Part paid, two payments: joining payments directly would count the total twice.
        Invoice(2, -75, 1000, "USD", 3);
        Pay(300, -50);
        Pay(200, -40);
        // A voided payment does not reduce the balance.
        Invoice(3, -60, 640, "USD", 2);
        Pay(640, -30, voided: true);
        // Fully settled by a credit note although the status was never updated.
        Invoice(4, -90, 450, "EUR", 2);
        Run("INSERT INTO CreditNotes VALUES (1,@0,450)", invoiceId);
        // Part credited.
        Invoice(5, -55, 800, "USD", 2);
        Run("INSERT INTO CreditNotes VALUES (2,@0,120.5)", invoiceId);
        // 0.1 + 0.2 is not exactly 0.3 in floating point; this invoice is fully paid.
        Invoice(6, -80, 0.3, "USD", 3);
        Pay(0.1, -60);
        Pay(0.2, -55);
        // None of these may count as unpaid.
        Invoice(1, -100, 5000, "USD", 5);
        Invoice(1, -100, 7000, "USD", 1);
        Invoice(1, -100, 9000, "USD", 2, deleted: true);
        Invoice(99, -100, 12345, "USD", 2);

        var lineId = 0;
        var shipmentId = 0;
        for (var i = 1; i <= 60; i++)
        {
            var ordered = -(62 - i);
            var status = i > 52 ? (i % 2 == 0 ? "NEW" : "PICKING") : i % 17 == 0 ? "CANCELLED" : "DONE";
            Run("INSERT INTO Orders VALUES (@0,@1,@2,@3,@4)", i, $"SO-{5000 + i}",
                random.Next(1, CustomerNames.Length + 1), Day(ordered), status);
            for (var line = random.Next(1, 4); line > 0; line--)
                Run("INSERT INTO OrderLines VALUES (@0,@1,@2,@3,@4)", ++lineId, i, random.Next(1, 11), random.Next(1, 9),
                    random.Next(4, 60) * 2.5);

            var late = i is 38 or 44 or 47 or 50;
            var promised = ordered + 7;
            string? shipped = status == "DONE" && !late ? Day(Math.Min(promised - 1, -1)) : null;
            string? cancelled = status == "CANCELLED" ? Day(ordered + 1) : null;
            Run("INSERT INTO Shipments VALUES (@0,@1,@2,@3,@4,@5)", ++shipmentId, $"SH-{7000 + i}", i,
                Day(late || status == "DONE" || status == "CANCELLED" ? promised : Math.Max(promised, 2)), shipped, cancelled);
        }

        transaction.Commit();
    }

    /// <summary>The ready-made cards, so the sample works without an AI key.</summary>
    public static IReadOnlyList<CardDefinition> Cards()
    {
        using var stream = typeof(SampleData).Assembly.GetManifestResourceStream("sample-cards.json")
            ?? throw new InvalidOperationException("The sample cards are missing from the build.");
        return System.Text.Json.JsonSerializer.Deserialize<List<CardDefinition>>(stream, CardDefinition.Json)!;
    }

    public static IReadOnlyDictionary<string, Dictionary<string, string>> Labels { get; } =
        new Dictionary<string, Dictionary<string, string>>
        {
            ["StatusId"] = new() { ["1"] = "Draft", ["5"] = "Cancelled" },
            ["Status"] = new() { ["NEW"] = "New", ["PICKING"] = "Picking" },
        };
}

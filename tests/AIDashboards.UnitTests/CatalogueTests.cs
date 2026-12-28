using AIDashboards.Ai;
using AIDashboards.Core;
using AIDashboards.Db;
using AIDashboards.Web.Services;

namespace AIDashboards.UnitTests;

public sealed class CatalogueTests
{
    [Fact]
    public void The_catalogue_holds_every_data_point_of_the_report()
    {
        Assert.Equal(13, Catalogue.Areas.Count);
        Assert.Equal(60, Catalogue.Areas.Sum(a => a.Now.Count));
        Assert.Equal(118, Catalogue.Areas.Sum(a => a.Trends.Count));
        Assert.All(Catalogue.Areas.SelectMany(a => a.Now), i => Assert.Contains(i.Rule, new[] { "overdue", "stuck", "limit", "worse" }));
        Assert.All(Catalogue.Areas.SelectMany(a => a.Worse), w => Assert.Contains(w.Bad, new[] { "up", "down" }));
    }

    [Fact]
    public void The_checklist_sent_is_that_of_the_areas_of_the_system()
    {
        var text = Catalogue.Checklist(Catalogue.Guess("E-commerce"));

        Assert.Contains("## E-commerce", text);
        Assert.Contains("## Inventory", text);
        Assert.DoesNotContain("## Manufacturing", text);
        Assert.DoesNotContain("http", text);
        // With nothing to go on, every area's urgent items are named.
        Assert.Contains("Manufacturing:", Catalogue.Checklist([]));
    }
}

public sealed class WatchedNumberTests : IDisposable
{
    private readonly SampleDatabase _db = new();

    public WatchedNumberTests()
    {
        // February to April are alike; May returns nearly twice the share. June is still running.
        _db.Sql("CREATE TABLE Sales (Id INTEGER PRIMARY KEY, SoldOn DATE, Amount DECIMAL, Returned DECIMAL)", write: true);
        foreach (var (month, returned) in new[] { ("2026-02", 5), ("2026-03", 5), ("2026-04", 5), ("2026-05", 9), ("2026-06", 90) })
            _db.Sql($"INSERT INTO Sales (SoldOn, Amount, Returned) VALUES ('{month}-10', 100, {returned})", write: true);
    }

    private static CardDefinition Returns(int percent) => new()
    {
        Kind = CardKind.Line, Category = CardCategory.GettingWorse, Title = "Rising returns", Noun = "Sales", Source = "Sales",
        Measures = [new Measure("returned", "sum", "Returned"), new Measure("sales", "sum", "Amount")],
        GroupBy = new GroupBy("SoldOn", "month"), Watch = new Watch("up", percent, "sales"), Detail = ["SoldOn", "Returned"],
    };

    [Fact]
    public async Task A_rate_shows_only_when_last_month_is_worse_than_usual_by_the_limit()
    {
        var result = await _db.Run(Returns(20));

        var change = Assert.Single(result.Changes!);
        Assert.Equal(("2026-05", 0.09m, 0.05m, true), (change.Month, change.Now, change.Usual, change.Worse));
        Assert.True(result.NeedsAttention());
        Assert.Equal(1, result.ItemCount);
        Assert.Equal("May 2026: 9%, up from a usual 5%", Display.Describe(Returns(20), change));
        // The rows behind it are last month's.
        Assert.Single((await new CardRunner(_db.Provider).RowsAsync(Returns(20), _db.Context)).Rows);
        Assert.False((await _db.Run(Returns(100))).NeedsAttention());
    }

    [Fact]
    public void Limits_can_be_changed_without_the_AI()
    {
        var card = new CardDefinition
        {
            Filters = [new Filter { Field = "StatusDate", Op = "<", Value = System.Text.Json.JsonSerializer.SerializeToElement(new DateToken("today", -3), CardDefinition.Json) }],
        };

        var limit = Assert.Single(Limits.Of(card));
        Assert.Equal(3, limit.Value);
        var changed = Limits.With(card, limit.Key, 7)!;
        Assert.Equal(-7, DateToken.TryRead(changed.Filters[0].Value!.Value)!.OffsetDays);
        Assert.Null(Limits.With(card, limit.Key, 0));
        Assert.Equal(50, Limits.With(Returns(20), "watch", 50)!.Watch!.Percent);
    }

    [Fact]
    public void Money_at_risk_comes_before_age()
    {
        var cards = new[] { (Name: "old", Money: 10m, Oldest: new DateOnly(2026, 1, 1)), (Name: "big", Money: 500m, Oldest: new DateOnly(2026, 6, 1)) };

        var order = Urgency.Order(cards, _ => CardCategory.OverdueWork, c => c.Oldest, _ => 0, c => c.Money);

        Assert.Equal(["big", "old"], order.Select(c => c.Name));
    }

    public void Dispose() => _db.Dispose();
}

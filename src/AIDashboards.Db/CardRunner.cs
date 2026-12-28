using System.Globalization;
using AIDashboards.Core;

namespace AIDashboards.Db;

public sealed class CardInvalidException(IReadOnlyList<string> errors) : Exception(string.Join(" ", errors))
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

/// <summary>
/// Validate, compile, guard, execute. Used for refresh and for showing rows. No AI involved. The tables are read
/// once and kept for every card this runner is given, so make a new one for each refresh.
/// </summary>
public sealed class CardRunner(IDatabaseProvider provider)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private SchemaCatalog? _catalog;

    /// <summary>Reads the tables now, which also shows whether the database answers. Needed before cards run side by side.</summary>
    public async Task LoadAsync(CancellationToken cancel = default) => _catalog ??= await provider.ReadCatalogAsync(cancel);

    public async Task<CardResult> RunAsync(CardDefinition card, QueryContext context, CancellationToken cancel = default)
    {
        var compiler = await PrepareAsync(card, cancel);
        if (card.Watch is { } watch) return await WatchAsync(compiler, card, watch, context, cancel);

        var (count, oldest, rows) = await SummaryAsync(compiler, card, context, cancel);
        var series = new List<SeriesPoint>();
        if (card.Kind is CardKind.Bar or CardKind.Line)
        {
            // A limited chart is run once per currency, so one currency cannot crowd out another.
            var perCurrency = card.Currency is not null && card.Limit is not null;
            var targets = perCurrency ? rows.Select(r => (true, r.Currency)).ToList() : [(false, (string?)null)];
            foreach (var target in targets)
                series.AddRange(await SeriesAsync(compiler.Series(card, context, target), cancel));
        }

        return new CardResult(count, oldest, rows, series);
    }

    private const int UsualMonths = 3;

    /// <summary>The months a watched card looks at: the last whole one and the three before it.</summary>
    private static QueryContext Months(QueryContext context, int count)
    {
        var thisMonth = new DateOnly(context.Today.Year, context.Today.Month, 1);
        return context with { From = thisMonth.AddMonths(-count), To = thisMonth.AddDays(-1) };
    }

    private async Task<CardResult> WatchAsync(CardCompiler compiler, CardDefinition card, Watch watch, QueryContext context,
        CancellationToken cancel)
    {
        var (count, _, rows) = await SummaryAsync(compiler, card, Months(context, 1), cancel);
        var range = Months(context, UsualMonths + 1);
        var values = await SeriesAsync(compiler.Series(card, range), cancel);
        var divisors = watch.Per is null ? null : (await SeriesAsync(
                compiler.Series(card, range, measure: card.Measures.First(m => m.Name == watch.Per)), cancel))
            .ToDictionary(p => (p.Currency, p.Label), p => p.Value);

        var months = Enumerable.Range(0, UsualMonths + 1)
            .Select(i => range.From!.Value.AddMonths(i).ToString("yyyy-MM", CultureInfo.InvariantCulture)).ToList();
        var series = new List<SeriesPoint>();
        var changes = new List<Change>();
        foreach (var currency in values.Select(p => p.Currency).Distinct())
        {
            var held = values.Where(p => p.Currency == currency).ToDictionary(p => p.Label, p => p.Value);
            decimal? At(string month)
            {
                if (divisors is null) return held.TryGetValue(month, out var plain) ? plain : null;
                return divisors.TryGetValue((currency, month), out var divisor) && divisor != 0
                    ? Math.Round(held.GetValueOrDefault(month) / divisor, 4)
                    : null;
            }

            var before = months.Take(UsualMonths).Select(At).OfType<decimal>().ToList();
            // A total with no rows last month really is zero; a rate with nothing to divide by is unknown.
            var now = At(months[^1]) ?? (divisors is null ? 0 : (decimal?)null);
            foreach (var month in months)
                if (At(month) is { } value) series.Add(new SeriesPoint(currency, month, value));
            // Too little history says nothing about what is usual.
            if (now is null || before.Count < 2) continue;
            var usual = Math.Round(before.Average(), 4);
            var step = Math.Abs(usual) * watch.Percent / 100;
            var worse = usual != 0 && (watch.Bad == "down" ? now <= usual - step : now >= usual + step);
            changes.Add(new Change(currency, months[^1], now.Value, usual, worse));
        }

        return new CardResult(count, null, rows, series, Changes: changes);
    }

    private async Task<(long Count, DateOnly? Oldest, List<SummaryRow> Rows)> SummaryAsync(
        CardCompiler compiler, CardDefinition card, QueryContext context, CancellationToken cancel)
    {
        var summary = await ExecuteAsync(compiler.Summary(card, context), cancel);
        var rows = new List<SummaryRow>();
        DateOnly? oldest = null;
        foreach (var row in summary.Rows)
        {
            object? Get(string column)
            {
                var index = summary.Columns.IndexOf(column);
                return index < 0 ? null : row[index];
            }

            var count = Convert.ToInt64(Get("__count"), CultureInfo.InvariantCulture);
            rows.Add(new SummaryRow(Get("__currency")?.ToString(), count,
                card.Measures.ToDictionary(m => m.Name, m => ToDecimal(Get(m.Name)))));
            if (Get("__oldest") is string text && text.Length >= 10 &&
                DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) &&
                (oldest is null || date < oldest))
                oldest = date;
        }

        return (rows.Sum(r => r.Count), oldest, rows);
    }

    private async Task<List<SeriesPoint>> SeriesAsync(CompiledQuery query, CancellationToken cancel)
    {
        var data = await ExecuteAsync(query, cancel);
        var currency = data.Columns.IndexOf("__currency");
        var label = data.Columns.IndexOf("__label");
        var value = data.Columns.IndexOf("__value");
        return data.Rows.Select(r => new SeriesPoint(
            currency < 0 ? null : r[currency]?.ToString(),
            r[label]?.ToString() ?? "(empty)",
            ToDecimal(r[value]) ?? 0)).ToList();
    }

    public async Task<DetailRows> RowsAsync(CardDefinition card, QueryContext context, CancellationToken cancel = default)
    {
        var compiler = await PrepareAsync(card, cancel);
        // A watched card lists the records of the month it judged.
        if (card.Watch is not null) context = Months(context, 1);
        var data = await ExecuteAsync(compiler.Detail(card, context), cancel);
        var truncated = data.Rows.Count > CardCompiler.DetailRowLimit;
        return new DetailRows(data.Columns, data.Rows.Take(CardCompiler.DetailRowLimit).ToList(), truncated);
    }

    private async Task<CardCompiler> PrepareAsync(CardDefinition card, CancellationToken cancel)
    {
        await LoadAsync(cancel);
        var catalog = _catalog!;
        var errors = CardValidator.Validate(card, catalog);
        if (errors.Count > 0) throw new CardInvalidException(errors);
        return new CardCompiler(provider.Dialect, catalog);
    }

    private Task<RawRows> ExecuteAsync(CompiledQuery query, CancellationToken cancel) =>
        provider.ExecuteAsync(QueryGuard.Check(query, provider.Dialect), Timeout, cancel);

    private static decimal? ToDecimal(object? value) => value switch
    {
        null => null,
        double number => Math.Round((decimal)number, 4),
        _ => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
    };
}

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AIDashboards.Core;

namespace AIDashboards.Db;

public sealed record AnalysedTable
{
    public string Name { get; init; } = "";
    public long? Rows { get; init; }
    public int Columns { get; init; }
    public int Score { get; init; }
    public bool Chosen { get; set; }
    /// <summary>True or false when the user decided; null when the app did.</summary>
    public bool? ChosenByUser { get; set; }
    /// <summary>Chosen for the things the business keeps track of, and not by hand.</summary>
    public bool ForTopic { get; init; }
    public string? LeftOut { get; init; }
    /// <summary>From recent rows only, so it is a guide and not a fact about the whole table.</summary>
    public DateOnly? Oldest { get; set; }
    public DateOnly? Newest { get; set; }
    /// <summary>Column names that hold a small set of codes. The codes themselves are not saved.</summary>
    public List<string> StatusColumns { get; set; } = [];
    public string? Problem { get; set; }
}

public sealed record Link(string FromTable, string FromColumn, string ToTable, string ToColumn, bool Inferred, int? MatchPercent = null)
{
    /// <summary>Worked out by the app, and sure enough to use without asking.</summary>
    public bool Strong { get; init; }

    /// <summary>A guess that somebody has to confirm before a card may rely on it.</summary>
    [JsonIgnore]
    public bool Doubtful => Inferred && !Strong;
}

/// <summary>Names, counts and dates. No rows and no values.</summary>
public sealed record AnalysisResult
{
    public List<AnalysedTable> Tables { get; init; } = [];
    public List<Link> Links { get; init; } = [];
    public string Fingerprint { get; init; } = "";
    /// <summary>Set when the time limit stopped the work early.</summary>
    public bool Partial { get; set; }

    /// <summary>
    /// Before there were limits the setup marked every table as decided by somebody. In such a result that says
    /// nothing about what was chosen by hand.
    /// </summary>
    [JsonIgnore]
    public bool MarkedBySetup => Tables.Count > 0 && Tables.All(t => t.ChosenByUser is not null) && !Tables.Any(t => t.ForTopic);
}

public sealed record TableChoices(IReadOnlySet<string> Added, IReadOnlySet<string> Removed)
{
    public static readonly TableChoices None = new(new HashSet<string>(), new HashSet<string>());

    /// <summary>The tables of each topic, most important first. Without topics the app chooses by score.</summary>
    public IReadOnlyList<IReadOnlyList<string>> Topics { get; init; } = [];

    /// <summary>Links that somebody added, from one table to another.</summary>
    public IReadOnlyList<(string From, string To)> Links { get; init; } = [];
}

public enum AnalysisStep { ReadingTables, ChoosingTables, CheckingData, FindingLinks, Done }

public sealed record AnalysisProgress(AnalysisStep Step, int Done, int Total);

public sealed partial class SchemaAnalyser(IAnalysisProvider provider)
{
    private const int LinkThresholdPercent = 95;
    // A few small numbers exist in almost any table, so a match on them says little.
    private const int StrongPercent = 99, StrongValues = 10;
    private const int MaximumCodes = 30;
    private const int MaximumFailuresInARow = 5;
    private const int RowsForUse = 20, MaximumAskedForUse = 1000;
    private static readonly TimeSpan RecentUseLimit = TimeSpan.FromMinutes(1), RecentUseTimeout = TimeSpan.FromSeconds(2);

    public TimeSpan TotalLimit { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan QueryTimeout { get; init; } = TimeSpan.FromSeconds(10);

    // Columns that may hold personal details are never looked at for codes.
    [GeneratedRegex("(?i)name|mail|phone|mobile|address|passw|token|secret|iban|account|ssn|passport|note|comment|desc")]
    private static partial Regex Personal();

    public async Task<AnalysisResult> RunAsync(TableChoices? choices = null, IProgress<AnalysisProgress>? progress = null,
        CancellationToken cancel = default)
    {
        choices ??= TableChoices.None;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TotalLimit);

        progress?.Report(new(AnalysisStep.ReadingTables, 0, 0));
        var structure = await provider.ReadStructureAsync(cancel);

        progress?.Report(new(AnalysisStep.ChoosingTables, 0, structure.Tables.Count));
        var leftOut = structure.Tables.ToDictionary(t => t.Name, TableRanker.WhyLeftOut);
        var candidates = structure.Tables.Where(t => leftOut[t.Name] is null).ToList();
        var guesses = LinkFinder.Candidates(candidates, candidates, structure.ForeignKeys).ToList();
        // Two columns that point to the same table count once.
        var links = structure.ForeignKeys.Select(f => (From: f.FromTable, To: f.ToTable))
            .Concat(guesses.Select(g => (From: g.From.Name, To: g.To.Name))).Where(l => l.From != l.To).ToHashSet();
        var pointedToBy = links.CountBy(l => l.To).ToDictionary();
        var pointsTo = links.CountBy(l => l.From).ToDictionary();
        int Score(TableDetail table, TableUse known) =>
            TableRanker.Score(table, pointedToBy.GetValueOrDefault(table.Name), pointsTo.GetValueOrDefault(table.Name), known);

        var newest = await NewestAsync(candidates.OrderByDescending(t => Score(t, TableUse.Unknown)).ToList(), progress, limit.Token);
        cancel.ThrowIfCancellationRequested();
        var use = TableRanker.Use(newest, links);
        var scores = structure.Tables.ToDictionary(t => t.Name, t => Score(t, use.GetValueOrDefault(t.Name)));

        var names = structure.Tables.Select(t => t.Name).ToHashSet();
        var added = choices.Added.Where(names.Contains).ToHashSet();
        var chosen = choices.Topics.Count > 0
            ? TopicTables.Choose(choices.Topics.Select(t => t.Where(n => names.Contains(n) && !choices.Removed.Contains(n)).ToList()).ToList(),
                added, links.Concat(choices.Links), candidates.Select(t => t.Name).Where(n => !choices.Removed.Contains(n)).ToHashSet(),
                n => scores[n], CardValidator.MaximumSteps)
            : candidates.OrderByDescending(t => scores[t.Name]).ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .Take(TableRanker.MaximumChosen).Select(t => t.Name).ToHashSet();
        chosen.UnionWith(added);
        chosen.ExceptWith(choices.Removed);

        var result = new AnalysisResult
        {
            Fingerprint = Fingerprint(structure),
            Tables = structure.Tables.Select(t => new AnalysedTable
            {
                Name = t.Name, Rows = t.Rows, Columns = t.Columns.Count, Score = scores[t.Name],
                Chosen = chosen.Contains(t.Name),
                ForTopic = choices.Topics.Count > 0 && chosen.Contains(t.Name) && !added.Contains(t.Name), LeftOut = leftOut[t.Name],
                Newest = newest.TryGetValue(t.Name, out var date) ? date : null,
                ChosenByUser = choices.Added.Contains(t.Name) ? true : choices.Removed.Contains(t.Name) ? false : null,
            }).ToList(),
        };
        result.Links.AddRange(structure.ForeignKeys.Select(f => new Link(f.FromTable, f.FromColumn, f.ToTable, f.ToColumn, false)));

        try
        {
            await CheckDataAsync(structure, chosen, guesses, result, progress, limit.Token);
            await TestLinksAsync(guesses.Where(g => chosen.Contains(g.From.Name)).ToList(), result, progress, limit.Token);
        }
        catch (Exception) when (limit.IsCancellationRequested && !cancel.IsCancellationRequested)
        {
            // Stop with what we have. A driver may report a cancelled command as its own error.
            result.Partial = true;
        }
        cancel.ThrowIfCancellationRequested();

        progress?.Report(new(AnalysisStep.Done, 1, 1));
        return result;
    }

    /// <summary>
    /// The newest date in the last few rows of each table, read through its key. A table without a key that counts
    /// upwards is not asked: its last rows cannot be found cheaply, so its use stays unknown.
    /// </summary>
    private async Task<Dictionary<string, DateOnly>> NewestAsync(IReadOnlyList<TableDetail> tables, IProgress<AnalysisProgress>? progress,
        CancellationToken cancel)
    {
        var compiler = new SampleCompiler(provider.Dialect);
        var newest = new Dictionary<string, DateOnly>();
        // A due date can be in the future and says nothing about use. The server can be a day ahead.
        var last = DateOnly.FromDateTime(DateTime.Today).AddDays(1);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(RecentUseLimit);
        var (done, failures) = (0, 0);
        foreach (var table in tables.Where(t => t.Key?.Kind == ColumnKind.Number).Take(MaximumAskedForUse))
        {
            progress?.Report(new(AnalysisStep.ChoosingTables, done++, tables.Count));
            var dates = table.Columns.Where(c => c.Kind == ColumnKind.Date).Select(c => c.Name).ToList();
            if (dates.Count == 0) continue;
            try
            {
                var rows = (await provider.ExecuteAsync(
                    QueryGuard.Check(compiler.Rows(table, dates, RowsForUse), provider.Dialect), RecentUseTimeout, limit.Token)).Rows;
                failures = 0;
                var seen = rows.SelectMany(r => r).Select(Date).OfType<DateOnly>().Where(d => d <= last).ToList();
                if (seen.Count > 0) newest[table.Name] = seen.Max();
            }
            catch (Exception) when (limit.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // Not knowing is not a reason to stop.
                if (++failures >= MaximumFailuresInARow) break;
            }
        }
        return newest;
    }

    /// <summary>One small query per chosen table gives its date range and its code columns.</summary>
    private async Task CheckDataAsync(DatabaseStructure structure, HashSet<string> chosen, List<LinkCandidate> guesses,
        AnalysisResult result, IProgress<AnalysisProgress>? progress, CancellationToken cancel)
    {
        var compiler = new SampleCompiler(provider.Dialect);
        var linked = structure.ForeignKeys.Select(f => (f.FromTable, f.FromColumn))
            .Concat(guesses.Select(g => (g.From.Name, g.Column))).ToHashSet();
        var done = 0;
        var failures = 0;

        foreach (var table in structure.Tables.Where(t => chosen.Contains(t.Name)))
        {
            cancel.ThrowIfCancellationRequested();
            progress?.Report(new(AnalysisStep.CheckingData, done++, chosen.Count));
            var dates = table.Columns.Where(c => c.Kind == ColumnKind.Date).Select(c => c.Name).ToList();
            var codes = table.Columns.Where(c => !c.IsKey && !linked.Contains((table.Name, c.Name)) && !Personal().IsMatch(c.Name) &&
                    (c.Type is "tinyint" or "smallint" or "int" || (c.Kind == ColumnKind.Text && (c.Length is > 0 and <= 30 || c.Type == "text"))))
                .Select(c => c.Name).ToList();
            if (dates.Count + codes.Count == 0) continue;

            var analysed = result.Tables.First(t => t.Name == table.Name);
            var columns = dates.Concat(codes).ToList();
            try
            {
                var rows = (await ExecuteAsync(compiler.Rows(table, columns), cancel)).Rows;
                failures = 0;

                var seen = rows.SelectMany(r => r.Take(dates.Count)).Select(Date).OfType<DateOnly>().ToList();
                if (seen.Count > 0) (analysed.Oldest, analysed.Newest) = (seen.Min(), seen.Max());

                for (var i = 0; i < codes.Count; i++)
                {
                    var values = rows.Select(r => r[dates.Count + i]).Where(v => v is not null).ToList();
                    var distinct = values.Distinct().Count();
                    // Values that hardly repeat are quantities or identifiers, not codes.
                    if (distinct > 0 && distinct <= MaximumCodes && values.Count >= distinct * 3)
                        analysed.StatusColumns.Add(codes[i]);
                }
            }
            catch (Exception error) when (error is not OperationCanceledException && !cancel.IsCancellationRequested)
            {
                analysed.Problem = error is TimeoutException ? "Too slow to read, skipped" : "Could not be read, skipped";
                if (++failures >= MaximumFailuresInARow) throw;
            }
        }
    }

    private async Task TestLinksAsync(List<LinkCandidate> guesses, AnalysisResult result,
        IProgress<AnalysisProgress>? progress, CancellationToken cancel)
    {
        var compiler = new SampleCompiler(provider.Dialect);
        var done = 0;
        var failures = 0;
        foreach (var guess in guesses)
        {
            cancel.ThrowIfCancellationRequested();
            progress?.Report(new(AnalysisStep.FindingLinks, done++, guesses.Count));
            try
            {
                var row = (await ExecuteAsync(compiler.LinkTest(guess.From, guess.Column, guess.To, guess.Key), cancel)).Rows[0];
                failures = 0;
                var total = Convert.ToInt64(row[0], CultureInfo.InvariantCulture);
                if (total == 0) continue;
                var percent = (int)(Convert.ToInt64(row[1], CultureInfo.InvariantCulture) * 100 / total);
                if (percent >= LinkThresholdPercent)
                    result.Links.Add(new Link(guess.From.Name, guess.Column, guess.To.Name, guess.Key, true, percent)
                    {
                        Strong = guess.Clear && percent >= StrongPercent && Convert.ToInt64(row[2], CultureInfo.InvariantCulture) >= StrongValues,
                    });
            }
            catch (Exception error) when (error is not OperationCanceledException && !cancel.IsCancellationRequested)
            {
                // The link is left out. A wrong link is worse than a missing one.
                if (++failures >= MaximumFailuresInARow) throw;
            }
        }
    }

    private Task<RawRows> ExecuteAsync(CompiledQuery query, CancellationToken cancel) =>
        provider.ExecuteAsync(QueryGuard.Check(query, provider.Dialect), QueryTimeout, cancel);

    private static DateOnly? Date(object? value) =>
        value is string text && text.Length >= 10 &&
        DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : null;

    private static string Fingerprint(DatabaseStructure structure)
    {
        var text = new StringBuilder();
        foreach (var table in structure.Tables.OrderBy(t => t.Name, StringComparer.Ordinal))
            foreach (var column in table.Columns)
                text.Append(table.Name).Append('\u001f').Append(column.Name).Append('\u001f').Append(column.Type).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}

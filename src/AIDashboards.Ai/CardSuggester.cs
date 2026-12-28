using System.Globalization;
using System.Text.Json;
using AIDashboards.Core;
using AIDashboards.Db;

namespace AIDashboards.Ai;

public sealed record Suggestion(CardDefinition Definition, List<Question> Questions, List<string> Assumptions, AiCard Original)
{
    public List<string> Warnings { get; set; } = [];
}

public sealed record LeftOut(string Title, string Reason);

/// <summary>The stages of building a set of cards, in the order they are shown.</summary>
public enum SuggestStep { Prepare, Attention, Trends, Review, Test, Correct }

public enum StepState { Waiting, Running, Done, Skipped }

/// <summary><see cref="Number"/> of <see cref="Total"/> and <see cref="Card"/> say which card is being tested.</summary>
public sealed record SuggestProgress(SuggestStep Step, StepState State, int Number = 0, int Total = 0, string Card = "");

public sealed record SuggestionSet(List<Suggestion> Cards, List<LeftOut> LeftOut);

/// <summary>One value of a column among recent rows, with its name from a lookup table when there is one.</summary>
public sealed record ValueOption(string Value, int Count, string? Label);

/// <summary>Asks the AI for cards and keeps only those that pass every check here. Code decides, not the AI.</summary>
public sealed class CardSuggester(IAnalysisProvider database, IAiProvider ai)
{
    public const int MaximumCards = 12;
    /// <summary>How many tables are described with their columns to work out what the system is.</summary>
    public const int SelectionCandidates = 200;
    /// <summary>More names than this do not fit in one request.</summary>
    public const int MaximumNames = 5000;
    /// <summary>The tables with the best score are described even when the AI does not pick them.</summary>
    private const int AlwaysDescribed = 60;
    /// <summary>
    /// The most requests one round of cards may send: two analysts, one review, one correction and one spare
    /// for a reply that could not be read. Nothing here repeats until it is satisfied.
    /// </summary>
    public const int MaximumRequests = 5;
    /// <summary>A check or correction that takes longer is given up, and the cards already made are used.</summary>
    public static readonly TimeSpan ReviewLimit = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Exactly what would be sent, so the owner can read it first.</summary>
    public static AiRequest CardsRequest(SchemaPayload schema,
        IReadOnlyDictionary<(string Topic, string Object), List<string>>? remembered = null, string ownerText = "", string business = "",
        string checklist = "")
    {
        var task = ownerText.Length == 0 ? "propose cards." : "create the one card the owner describes, or say what is missing. Return no other card.";
        var user = $"""
            Task: {task}
            Already confirmed by the owner: {JsonSerializer.Serialize(Sendable(schema, remembered))}
            Owner's request (may be empty): {ownerText}
            Business context (may be empty): {business}
            {(checklist.Length == 0 ? "" : $"<checklist>\n{checklist}\n</checklist>\n")}<database_schema>
            {schema.Json}
            </database_schema>
            """;
        return new AiRequest("Suggest cards", Prompts.ProposeCards, user, Prompts.CardsSchema);
    }

    /// <summary>Money at risk first, then late work, then everything else.</summary>
    public static int Value(CardCategory category) => category switch
    {
        CardCategory.OverdueMoney => 0,
        CardCategory.OverdueWork => 1,
        _ => 2,
    };

    private static int Value(string category) => Enum.TryParse<CardCategory>(category, true, out var known) ? Value(known) : 2;

    private const string Private = "answered, values kept private";

    /// <summary>
    /// The remembered answers as they may be sent. Picked values are data from the owner's tables, so one is
    /// included only when the schema already holds it with permission. The app applies the answers itself.
    /// </summary>
    private static Dictionary<string, List<string>> Sendable(SchemaPayload schema,
        IReadOnlyDictionary<(string Topic, string Object), List<string>>? remembered)
    {
        var sent = new Dictionary<string, List<string>>();
        foreach (var ((topic, about), answer) in remembered ?? new Dictionary<(string, string), List<string>>())
        {
            if (topic == "link") sent[$"{topic} {about}"] = answer;
            else if (topic.StartsWith("values:", StringComparison.Ordinal))
                sent[$"{topic} {about}"] = answer.All(v => schema.Holds(about, v)) ? answer : [Private];
            // Anything else is a setting of the app.
        }
        return sent;
    }

    /// <summary>An earlier card can name values that were sent with a permission since withdrawn.</summary>
    private static AiCard Sendable(SchemaPayload schema, AiCard card) => card with
    {
        Questions = card.Questions.Select(q => q with
        {
            Suggested = q.Suggested?.Where(v => schema.Column(q.Column[(q.Column.LastIndexOf('.') + 1)..]) is { } found &&
                schema.Holds($"{found.Table.Name}.{found.Column.Name}", v)).ToList(),
        }).ToList(),
    };

    private static List<string> Candidates(IEnumerable<AnalysedTable> analysed) =>
        analysed.Where(t => t.LeftOut is null).OrderByDescending(t => t.Score).Take(MaximumNames).Select(t => t.Name).ToList();

    /// <summary>
    /// The names of all tables, without columns, so that an important one with an unclear name is seen too.
    /// Null when there are few enough to send their columns at once.
    /// </summary>
    public static (AiRequest Request, Dictionary<string, string> Ids)? NamesRequest(IEnumerable<AnalysedTable> analysed)
    {
        var names = Candidates(analysed);
        if (names.Count <= SelectionCandidates) return null;
        var ids = names.Select((name, i) => (Id: $"t{i + 1}", Name: name)).ToDictionary(t => t.Id, t => t.Name);
        // One short text for each, because there can be thousands.
        var tables = JsonSerializer.Serialize(new { tables = ids.Select(t => $"{t.Key} {t.Value}") });
        return (new AiRequest("Choose tables", Prompts.SelectTables, $"<database_tables>\n{tables}\n</database_tables>", Prompts.SelectionSchema), ids);
    }

    /// <summary>Table and column names only, to work out what the system is.</summary>
    /// <param name="names">The tables to describe. Without it, all that could be sent.</param>
    public static (AiRequest Request, Dictionary<string, string> Ids) UnderstandRequest(
        DatabaseStructure structure, IEnumerable<AnalysedTable> analysed, IReadOnlyList<string>? names = null)
    {
        var found = structure.Tables.ToDictionary(t => t.Name);
        var ids = new Dictionary<string, string>();
        var tables = new List<object>();
        foreach (var name in names ?? Candidates(analysed))
        {
            if (!found.TryGetValue(name, out var table)) continue;
            var id = $"t{ids.Count + 1}";
            ids[id] = name;
            tables.Add(new { id, name, columns = table.Columns.Select(c => c.Name) });
        }
        var user = $"<database_tables>\n{JsonSerializer.Serialize(new { tables })}\n</database_tables>";
        return (new AiRequest("Understand database", Prompts.Understand, user, Prompts.UnderstandSchema), ids);
    }

    /// <summary>What the AI picked by name, with the tables the app itself is surest of.</summary>
    private async Task<List<string>?> PickAsync(IReadOnlyList<AnalysedTable> analysed, CancellationToken cancel)
    {
        if (NamesRequest(analysed) is not var (request, ids)) return null;
        var picked = (await AskAsync<Selection>(request, cancel)).Tables.Where(ids.ContainsKey).Select(id => ids[id]).Distinct()
            .Take(SelectionCandidates - AlwaysDescribed);
        return Candidates(analysed).Take(AlwaysDescribed).Concat(picked).Concat(Candidates(analysed)).Distinct().Take(SelectionCandidates).ToList();
    }

    private sealed record Selection(List<string> Tables);

    public async Task<BusinessProfile> UnderstandAsync(DatabaseStructure structure, IReadOnlyList<AnalysedTable> analysed,
        CancellationToken cancel = default)
    {
        var (request, ids) = UnderstandRequest(structure, analysed, await PickAsync(analysed, cancel));
        var reply = await AskAsync<BusinessProfile>(request, cancel);
        static string Cut(string? text, int length) => text is null ? "" : text.Length <= length ? text : text[..length];
        // Ids are turned back into table names; an entity that names no real table is dropped.
        var entities = reply.Entities
            .Select(e => new BusinessEntity(Cut(e.Name, 60), Cut(e.Description, 200),
                e.Tables.Where(ids.ContainsKey).Select(id => ids[id]).Distinct().ToList()))
            .Where(e => e.Name.Length > 0 && e.Tables.Count > 0).Take(20)
            .Select((e, i) => e with { Use = i < BusinessProfile.FirstTopics }).ToList();
        if (entities.Count == 0) throw new AiException("The AI did not recognise anything in the database.", retry: true);
        return new BusinessProfile
        {
            SystemType = Cut(reply.SystemType, 80),
            Summary = Cut(reply.Summary, 400),
            Areas = reply.Areas.Where(Catalogue.Names.Contains).Distinct().ToList(),
            Entities = entities,
            Goals = reply.Goals.Take(8).Select((g, i) => new BusinessGoal(Cut(g.Title, 80), Cut(g.Description, 200)) { Use = i < 4 }).ToList(),
        };
    }

    public async Task<SuggestionSet> SuggestAsync(SchemaPayload schema, IReadOnlyList<Link> links, QueryContext context,
        IReadOnlyDictionary<(string Topic, string Object), List<string>> remembered,
        string ownerText = "", AiCard? previous = null, CancellationToken cancel = default)
    {
        var request = CardsRequest(schema, remembered, ownerText);
        if (previous is not null)
            request = request with { User = $"{request.User}\nThe card the owner wants changed:\n{JsonSerializer.Serialize(Sendable(schema, previous), Web)}" };

        return await FinishAsync(request, await AskAsync(request, cancel), schema, links, context, remembered, cancel);
    }

    /// <summary>
    /// Three agents: one looks for what needs attention, one for trends, and a reviewer checks what both
    /// proposed. The two analysts work at the same time. All see the same names the single request would, and no rows or numbers. The app's own
    /// checks still decide what is kept.
    /// </summary>
    public async Task<SuggestionSet> SuggestTeamAsync(SchemaPayload schema, IReadOnlyList<Link> links, QueryContext context,
        IReadOnlyDictionary<(string Topic, string Object), List<string>> remembered, CancellationToken cancel = default,
        string business = "", string checklist = "", IProgress<SuggestProgress>? progress = null)
    {
        var request = CardsRequest(schema, remembered, business: business, checklist: checklist);
        var left = new Budget(MaximumRequests);
        // When the main request fails there is no use in paying for the other one to finish.
        using var other = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        progress?.Report(new(SuggestStep.Attention, StepState.Running));
        var attentionTask = AskAsync(request, cancel, left);
        progress?.Report(new(SuggestStep.Trends, StepState.Running));
        var trendsTask = TrendsAsync(request with { Purpose = "Suggest trends", System = Prompts.ProposeTrends }, progress, other.Token, left);

        AiReplyCards attention;
        try
        {
            attention = await attentionTask;
        }
        catch
        {
            other.Cancel();
            await trendsTask.ContinueWith(_ => { }, TaskScheduler.Default);
            throw;
        }
        progress?.Report(new(SuggestStep.Attention, StepState.Done));
        var trends = await trendsTask;

        var proposed = new AiReplyCards
        {
            Cards = attention.Cards.Concat(trends.Cards).DistinctBy(c => c.Title.ToLowerInvariant()).Take(MaximumCards).ToList(),
            NotPossible = attention.NotPossible.Concat(trends.NotPossible).ToList(),
        };
        var review = request with
        {
            Purpose = "Review cards",
            System = Prompts.ReviewCards,
            User = $"{request.User}\nThe analysts proposed:\n{JsonSerializer.Serialize(proposed.Cards, Web)}",
            Schema = Prompts.ReviewSchema,
        };
        var final = proposed;
        if (proposed.Cards.Count > 0)
        {
            progress?.Report(new(SuggestStep.Review, StepState.Running));
            var checkedByAi = await InTimeAsync(limit => AskAsync<AiReview>(review, limit, left), cancel);
            if (checkedByAi is not null) final = Apply(proposed, checkedByAi);
            progress?.Report(new(SuggestStep.Review, checkedByAi is null ? StepState.Skipped : StepState.Done));
        }
        else progress?.Report(new(SuggestStep.Review, StepState.Skipped));
        return await FinishAsync(request, final, schema, links, context, remembered, cancel, progress, left);
    }

    /// <summary>Null when the request failed or did not answer in time.</summary>
    private static async Task<T?> InTimeAsync<T>(Func<CancellationToken, Task<T>> ask, CancellationToken cancel) where T : class
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(ReviewLimit);
        try
        {
            return await ask(limit.Token);
        }
        catch (AiException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return null;
        }
    }

    private static AiReplyCards Apply(AiReplyCards proposed, AiReview review)
    {
        var fixes = review.Fixed.DistinctBy(f => f.Was, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(f => f.Was, f => f.Card, StringComparer.OrdinalIgnoreCase);
        var dropped = review.Drop.Where(d => !fixes.ContainsKey(d.Title)).ToList();
        var cards = proposed.Cards.Where(c => dropped.All(d => !d.Title.Equals(c.Title, StringComparison.OrdinalIgnoreCase)))
            .Select(c => fixes.GetValueOrDefault(c.Title, c)).ToList();
        // A review that leaves nothing is more likely a bad reply than all bad cards.
        if (cards.Count == 0) return proposed;
        return proposed with
        {
            Cards = cards,
            NotPossible = proposed.NotPossible.Concat(dropped.Select(d => new NotPossible(d.Title, d.Reason))).ToList(),
        };
    }

    /// <summary>Counts requests down. The two analysts draw on it at the same time.</summary>
    private sealed class Budget(int requests)
    {
        private int _left = requests;
        public bool Take() => Interlocked.Decrement(ref _left) >= 0;
    }

    private async Task<AiReplyCards> TrendsAsync(AiRequest request, IProgress<SuggestProgress>? progress, CancellationToken cancel,
        Budget left)
    {
        try
        {
            var reply = await AskAsync(request, cancel, left);
            progress?.Report(new(SuggestStep.Trends, StepState.Done));
            return reply;
        }
        catch (AiException)
        {
            // The cards that need attention matter most, and do not depend on this.
            progress?.Report(new(SuggestStep.Trends, StepState.Skipped));
            return new AiReplyCards();
        }
    }

    private async Task<SuggestionSet> FinishAsync(AiRequest request, AiReplyCards reply, SchemaPayload schema,
        IReadOnlyList<Link> links, QueryContext context,
        IReadOnlyDictionary<(string Topic, string Object), List<string>> remembered, CancellationToken cancel,
        IProgress<SuggestProgress>? progress = null, Budget? left = null)
    {
        var first = await CheckAsync(reply, schema, links, context, remembered, cancel, progress);
        if (first.Errors.Count == 0) return first.Set;

        // One correction and no more, asking only for the cards that failed. The problems name tables,
        // columns and rules, never data.
        var retry = request with
        {
            Purpose = "Correct cards",
            User = $"{request.User}\nThese cards of yours had problems:\n{JsonSerializer.Serialize(first.Failed, Web)}\n" +
                   $"The problems:\n{string.Join("\n", first.Errors)}\nSend only these cards again, corrected.",
        };
        progress?.Report(new(SuggestStep.Correct, StepState.Running));
        var corrected = await InTimeAsync(limit => AskAsync(retry, limit, left), cancel);
        if (corrected is null)
        {
            progress?.Report(new(SuggestStep.Correct, StepState.Skipped));
            return first.Set;
        }

        var second = await CheckAsync(corrected with { NotPossible = [] }, schema, links, context, remembered, cancel, progress);
        progress?.Report(new(SuggestStep.Correct, StepState.Done));
        var had = first.Set.Cards.Select(c => c.Definition.Title).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = second.Set.Cards.Where(c => had.Add(c.Definition.Title)).ToList();
        return new SuggestionSet([.. first.Set.Cards, .. added],
            first.Set.LeftOut.Where(l => !had.Contains(l.Title)).ToList());
    }

    private Task<AiReplyCards> AskAsync(AiRequest request, CancellationToken cancel, Budget? left = null) =>
        AskAsync<AiReplyCards>(request, cancel, left);

    private async Task<T> AskAsync<T>(AiRequest request, CancellationToken cancel, Budget? left = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (left is not null && !left.Take()) throw new AiException("The limit on AI requests for one round was reached.");
            try
            {
                return Read<T>((await ai.CompleteAsync(request, cancel)).Json);
            }
            catch (AiException error) when (error.Retry && attempt == 1)
            {
            }
        }
    }

    private static T Read<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, Web) ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new AiException("The AI reply could not be read.", retry: true);
        }
    }

    private async Task<(SuggestionSet Set, List<string> Errors, List<AiCard> Failed)> CheckAsync(AiReplyCards reply, SchemaPayload schema,
        IReadOnlyList<Link> links, QueryContext context,
        IReadOnlyDictionary<(string Topic, string Object), List<string>> remembered, CancellationToken cancel,
        IProgress<SuggestProgress>? progress)
    {
        var cards = new List<Suggestion>();
        var leftOut = reply.NotPossible.Select(n => new LeftOut(n.Idea, n.Missing)).ToList();
        var allErrors = new List<string>();
        var failed = new List<AiCard>();
        var catalog = await database.ReadCatalogAsync(cancel);

        var total = Math.Min(reply.Cards.Count, MaximumCards);
        // When there are too many, the most valuable kinds are kept.
        foreach (var (card, number) in reply.Cards.OrderBy(c => Value(c.Definition.Category)).Take(MaximumCards).Select((c, i) => (c, i + 1)))
        {
            progress?.Report(new(SuggestStep.Test, StepState.Running, number, total, card.Title));
            var mapped = CardMapper.Map(card, schema, links);
            var errors = mapped.Errors;
            foreach (var question in mapped.Questions)
                if (question.Memory is { } key && remembered.TryGetValue(key, out var answer))
                    question.Answer = [.. answer];

            // The AI's choice is used only when every value it names is one that was sent to it.
            foreach (var question in mapped.Questions.Where(q => q is { Kind: "values", Answer: null, Suggested.Count: > 0 }))
                if (schema.Values(question.Table, question.Column) is { } held &&
                    question.Suggested.All(s => held.Any(v => v.Value == s)))
                {
                    question.Answer = question.Suggested.Distinct().ToList();
                    question.Labels = held.Where(v => v.Label is not null && question.Answer.Contains(v.Value))
                        .ToDictionary(v => v.Value, v => v.Label!);
                    question.ByAi = true;
                }

            var suggestion = new Suggestion(mapped.Definition, mapped.Questions, [.. card.Assumptions.Take(5), .. mapped.Assumptions.Distinct()], card);
            if (errors.Count == 0 && mapped.Questions.Any(q => q.Kind == "link" && q.Answer is ["no"]))
            {
                leftOut.Add(new LeftOut(mapped.Definition.Title, "It relies on a connection between your records that you said is wrong."));
                continue;
            }
            if (errors.Count == 0)
                errors = CardValidator.Validate(CardMapper.Resolve(mapped.Definition, mapped.Questions, catalog), catalog);

            if (errors.Count == 0)
            {
                try
                {
                    suggestion.Warnings = await TryRunAsync(suggestion, catalog, context, cancel);
                    cards.Add(suggestion);
                    continue;
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    errors = [error is TimeoutException ? "The query was too slow." : "The query could not run."];
                }
            }

            failed.Add(card);
            allErrors.AddRange(errors.Select(e => $"{mapped.Definition.Title}: {e}"));
            leftOut.Add(new LeftOut(mapped.Definition.Title.Length > 0 ? mapped.Definition.Title : card.Title,
                "We could not work out a reliable number for this, so we did not show it."));
        }
        progress?.Report(new(SuggestStep.Test, StepState.Done, total, total));
        return (new SuggestionSet(cards, leftOut), allErrors, failed);
    }

    /// <summary>Runs the card's queries and returns anything that looks odd about the result.</summary>
    public async Task<List<string>> TryRunAsync(Suggestion card, SchemaCatalog catalog, QueryContext context,
        CancellationToken cancel = default)
    {
        var definition = CardMapper.Resolve(card.Definition, card.Questions, catalog);
        var runner = new CardRunner(database);
        var result = await runner.RunAsync(definition, context, cancel);
        await runner.RowsAsync(definition, context, cancel);

        var warnings = new List<string>();
        // With values still to be picked, the counts mean nothing yet.
        if (card.Questions.Any(q => q.Kind == "values" && q.Answer is null)) return warnings;
        if (result.Changes is { Count: 0 }) warnings.Add("There is not enough history yet to say what is usual, so this will stay hidden.");
        else if (definition.Watch is null && result.ItemCount == 0) warnings.Add("Nothing matches this rule today. Check that is what you expect.");
        else if (definition.Watch is null && definition.Filters.Count > 0)
        {
            var everything = await runner.RunAsync(definition with
            {
                Category = CardCategory.Insight, Watch = null, Money = null,
                Kind = CardKind.Number, Filters = [], GroupBy = null, Currency = null, AgeFrom = null, Limit = null,
                Measures = [new Measure("n", "count")],
            }, context, cancel);
            if (everything.ItemCount == result.ItemCount) warnings.Add("Every row matches, so the conditions may not be doing anything.");
        }
        return warnings;
    }

    /// <summary>The values to choose from, read locally from recent rows. They are not sent to the AI.</summary>
    public async Task<List<ValueOption>> ValuesAsync(DatabaseStructure structure, IReadOnlyList<Link> links,
        string tableName, string columnName, CancellationToken cancel = default)
    {
        var table = structure.Tables.First(t => t.Name == tableName);
        var compiler = new SampleCompiler(database.Dialect);
        var rows = await ExecuteAsync(compiler.Rows(table, [columnName]), cancel);

        var labels = new Dictionary<string, string>();
        var link = links.FirstOrDefault(l => l.FromTable == tableName && l.FromColumn == columnName);
        if (link is not null && structure.Tables.FirstOrDefault(t => t.Name == link.ToTable) is { } lookup &&
            lookup.Columns.FirstOrDefault(c => c.Kind == ColumnKind.Text) is { } text)
        {
            foreach (var row in (await ExecuteAsync(compiler.Rows(lookup, [link.ToColumn, text.Name]), cancel)).Rows)
                if (row[0] is { } key && row[1] is { } label)
                    labels[Text(key)] = Text(label);
        }

        return rows.Rows.Select(r => r[0]).Where(v => v is not null).GroupBy(v => Text(v!))
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).Take(50)
            .Select(g => new ValueOption(g.Key, g.Count(), labels.GetValueOrDefault(g.Key))).ToList();

        static string Text(object value) => Convert.ToString(value, CultureInfo.InvariantCulture)!;
    }

    private const int MaximumSharedValues = 20;
    private const int MaximumValueLength = 30;
    private static readonly string[] CodeWords = ["status", "state", "type", "stage", "priority"];

    /// <summary>
    /// The names held by status and type columns and their lookup tables, so the AI can tell what "unpaid" means.
    /// Only short text from columns with few values. This is shown to the owner before it is sent.
    /// </summary>
    public async Task<Dictionary<(string, string), List<ValueOption>>> StatusValuesAsync(DatabaseStructure structure,
        IReadOnlyList<AnalysedTable> analysed, IReadOnlyList<Link> links, CancellationToken cancel = default)
    {
        static bool Coded(string name) => CodeWords.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase));

        var wanted = new HashSet<(string Table, string Column)>();
        foreach (var table in analysed.Where(t => t.Chosen))
        {
            if (structure.Tables.FirstOrDefault(t => t.Name == table.Name) is not { } detail) continue;
            foreach (var column in detail.Columns)
                if (table.StatusColumns.Contains(column.Name) && column.Kind == ColumnKind.Text && Coded(column.Name))
                    wanted.Add((table.Name, column.Name));
        }
        // A status kept as a number gets its names from the table it points to.
        foreach (var link in links.Where(l => Coded(l.FromColumn) || Coded(l.ToTable)))
        {
            if (!analysed.Any(t => t.Chosen && t.Name == link.FromTable)) continue;
            if (structure.Tables.FirstOrDefault(t => t.Name == link.ToTable) is not { } lookup ||
                lookup.Columns.FirstOrDefault(c => c.Kind == ColumnKind.Text) is not { } text) continue;
            wanted.Add((lookup.Name, text.Name));
            wanted.Add((link.FromTable, link.FromColumn));
        }

        var result = new Dictionary<(string, string), List<ValueOption>>();
        foreach (var (table, column) in wanted.Order())
        {
            var values = await ValuesAsync(structure, links, table, column, cancel);
            if (values.Count is > 0 and <= MaximumSharedValues &&
                values.All(v => v.Value.Length <= MaximumValueLength && (v.Label?.Length ?? 0) <= MaximumValueLength))
                result[(table, column)] = values.OrderBy(v => v.Value, StringComparer.Ordinal).ToList();
        }
        return result;
    }

    private Task<RawRows> ExecuteAsync(CompiledQuery query, CancellationToken cancel) =>
        database.ExecuteAsync(QueryGuard.Check(query, database.Dialect), QueryTimeout, cancel);
}

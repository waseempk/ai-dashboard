using System.Text.Json;
using AIDashboards.Ai;
using AIDashboards.Core;
using AIDashboards.Data;
using AIDashboards.Db;
using Microsoft.EntityFrameworkCore;

namespace AIDashboards.Web.Services;

public sealed record CardReview(AiCard Original, List<Question> Questions, List<string> Assumptions, List<string> Warnings);

public sealed record ProposedCard(int Id, CardDefinition Definition, CardReview Review)
{
    /// <summary>True for a new version of a card that is on the dashboard.</summary>
    public bool WasLive { get; init; }
    /// <summary>What it is about, in the owner's words. Empty when that is not known.</summary>
    public string Topic { get; init; } = "";
}

/// <summary>Numbers and the first rows of a proposed card, read now.</summary>
public sealed record CardPreview(string Rule, List<string> Conditions, CardResult Result, DetailRows Rows, CardDefinition Definition);

/// <summary><see cref="Names"/> lists, one column per line, the status names that can be sent.</summary>
public sealed record SuggestScreen(AiRequest Cards, List<string> Names);

/// <summary>What identifying the system sends.</summary>
/// <param name="Names">With many tables, their names go first and the AI picks. Null when there are few.</param>
/// <param name="Columns">With many tables, everything the second request can hold. It describes at most
/// <see cref="CardSuggester.SelectionCandidates"/> of these.</param>
public sealed record UnderstandScreen(AiRequest? Names, AiRequest Columns);

/// <summary>Everything between asking the AI and a card reaching the dashboard.</summary>
public sealed class ReviewService(
    IDbContextFactory<AppDbContext> factory,
    ConnectionService connections,
    AiSettingsService ai,
    DashboardService dashboard,
    ICurrentUser current)
{
    private sealed record Workspace(
        Connection Connection, IServerProvider Database, DatabaseStructure Structure, AnalysisResult Analysis, QueryContext Context)
    {
        public Dictionary<(string, string), List<ValueOption>>? Values { get; init; }

        public SchemaPayload Payload() =>
            new(Structure, Analysis.Tables.Where(t => t.Chosen).Select(t => t.Name), Analysis.Links, Values);
    }

    private Task<Me> EditorAsync() => current.RequireAsync(UserRole.Editor);

    /// <summary>One of the signed-in person's own cards, on a database they may use. Nobody can change another's.</summary>
    private async Task<Card> OwnAsync(AppDbContext db, int cardId, CancellationToken cancel = default)
    {
        var me = await EditorAsync();
        return await Access.Own(db, me).Include(c => c.Versions).SingleOrDefaultAsync(c => c.Id == cardId, cancel)
               ?? throw new UnauthorizedAccessException("That card is not yours to change.");
    }

    /// <summary>The same, for a card that waits for approval or is being edited. An approved one is not changed in place.</summary>
    private async Task<Card> WaitingAsync(AppDbContext db, int cardId, CancellationToken cancel = default) =>
        await OwnAsync(db, cardId, cancel) is var card && (card.State == CardState.Proposed || card.DraftReviewJson is not null)
            ? card
            : throw new InvalidOperationException("This card is not being edited. Press Edit first.");

    private static string ReviewOf(Card card) => card.DraftReviewJson ?? card.ReviewJson!;

    private static void SetReview(Card card, CardReview review)
    {
        var json = JsonSerializer.Serialize(review);
        if (card.DraftReviewJson is null) card.ReviewJson = json;
        else card.DraftReviewJson = json;
    }

    /// <summary>The database of a card, or else the one the person is working with.</summary>
    private async Task<Workspace> OpenAsync(CancellationToken cancel = default, int? cardId = null)
    {
        await EditorAsync();
        await using var db = await factory.CreateDbContextAsync(cancel);
        var id = cardId is { } card
            ? (await OwnAsync(db, card, cancel)).ConnectionId
            : (await connections.CurrentAsync())?.Id;
        var connection = await db.Connections.AsNoTracking().SingleAsync(c => c.Id == id && c.DbType != "sqlite", cancel);
        var analysis = await connections.LatestAnalysisAsync(connection.Id)
            ?? throw new InvalidOperationException("The database has not been studied yet.");
        var database = connections.Provider(connection);
        var structure = await database.ReadStructureAsync(cancel);
        var links = await connections.LinksAsync(analysis.Result.Links, connection.Id);
        var result = analysis.Result with { Links = links };
        var values = await connections.SharesValuesAsync(connection.Id) == true
            ? await new CardSuggester(database, null!).StatusValuesAsync(structure, result.Tables, links, cancel)
            : null;
        return new Workspace(connection, database, structure, result,
            new QueryContext(DashboardService.Today(connection.TimeZone), connection.FinancialYearStartMonth)) { Values = values };
    }

    private static async Task<Dictionary<(string, string), List<string>>> AnswersAsync(AppDbContext db, int connectionId) =>
        // Hand-added links and the business profile are kept in the same table but are not lists.
        (await db.Answers.AsNoTracking()
            .Where(a => a.ConnectionId == connectionId && a.Topic != "manualLink" && a.Topic != "profile").ToListAsync())
        .ToDictionary(a => (a.Topic, a.ObjectRef), a => JsonSerializer.Deserialize<List<string>>(a.AnswerJson)!);

    /// <summary>What would be sent, built without sending anything.</summary>
    public async Task<SuggestScreen> PrepareAsync(CancellationToken cancel = default, string ownerText = "", bool offerValues = false, string business = "", string checklist = "")
    {
        var work = await OpenAsync(cancel);
        // To ask permission, the names are read here and shown. Nothing is sent by this method.
        if (offerValues && work.Values is null && (await current.GetAsync()).IsAdmin)
            work = work with
            {
                Values = await new CardSuggester(work.Database, null!)
                    .StatusValuesAsync(work.Structure, work.Analysis.Tables, work.Analysis.Links, cancel),
            };
        await using var db = await factory.CreateDbContextAsync(cancel);
        var remembered = await AnswersAsync(db, work.Connection.Id);
        return new SuggestScreen(
            CardSuggester.CardsRequest(work.Payload(), remembered, ownerText, business, checklist),
            (work.Values ?? [])
                .DistinctBy(v => string.Join("|", v.Value.Select(x => x.Label ?? x.Value).Order()))
                .Select(v => $"{v.Key.Item1}.{v.Key.Item2}: {string.Join(", ", v.Value.Select(x => x.Label ?? x.Value))}")
                .ToList());
    }

    private async Task<(CardSuggester Suggester, Workspace Work)> SuggesterAsync(CancellationToken cancel, int? cardId = null)
    {
        var work = await OpenAsync(cancel, cardId);
        var provider = await ai.ProviderAsync() ?? throw new AiException("Add your AI key under AI settings first.");
        return (new CardSuggester(work.Database, ai.Recorded(provider, work.Connection.Id)), work);
    }

    /// <summary>What identifying the system would send: table and column names. Nothing is sent by this method.</summary>
    public async Task<UnderstandScreen> PrepareUnderstandAsync(CancellationToken cancel = default)
    {
        var work = await OpenAsync(cancel);
        return new UnderstandScreen(CardSuggester.NamesRequest(work.Analysis.Tables)?.Request,
            CardSuggester.UnderstandRequest(work.Structure, work.Analysis.Tables).Request);
    }

    public async Task<BusinessProfile> UnderstandAsync(CancellationToken cancel)
    {
        await current.RequireAsync(UserRole.Admin);
        var (suggester, work) = await SuggesterAsync(cancel);
        return await suggester.UnderstandAsync(work.Structure, work.Analysis.Tables, cancel);
    }

    /// <summary>Replaces any cards still waiting with a new set of suggestions.</summary>
    public async Task<int> SuggestAsync(CancellationToken cancel, string ownerText = "", string business = "", string checklist = "",
        IProgress<SuggestProgress>? progress = null)
    {
        var (suggester, work) = await SuggesterAsync(cancel);
        await using var db = await factory.CreateDbContextAsync(cancel);
        var remembered = await AnswersAsync(db, work.Connection.Id);
        // A whole new round goes to the analysts and the reviewer. A described card is one request.
        var set = ownerText.Length == 0
            ? await suggester.SuggestTeamAsync(work.Payload(), work.Analysis.Links, work.Context, remembered, cancel, business, checklist, progress)
            : await suggester.SuggestAsync(work.Payload(), work.Analysis.Links, work.Context, remembered, ownerText, cancel: cancel);

        var me = await EditorAsync();
        var cards = await db.Cards.Include(c => c.Versions)
            .Where(c => c.State != CardState.Removed && c.OwnerId == me.Id && c.ConnectionId == work.Connection.Id)
            .ToListAsync(cancel);
        // A described card is added to the ones waiting; a new round replaces them. A confirmed card that
        // was opened again is waiting too, and is never thrown away.
        var replaced = ownerText.Length > 0 ? []
            : cards.Where(c => c.State == CardState.Proposed && c.Versions.All(v => v.ConfirmedUtc == default)).ToList();
        // Cards the owner already has are not offered again.
        var kept = cards.Except(replaced)
            .Select(c => CardDefinition.Parse(c.Versions.OrderByDescending(v => v.Id).First().DefinitionJson).Title)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        db.Cards.RemoveRange(replaced);
        var added = Ordered(set.Cards.Where(c => !kept.Contains(c.Definition.Title)), work.Analysis.Tables,
            DateOnly.FromDateTime(DateTime.Today));
        foreach (var card in added) db.Cards.Add(Proposed(work.Connection.Id, me.Id, card));
        var connection = await db.Connections.SingleAsync(c => c.Id == work.Connection.Id, cancel);
        connection.LeftOutJson = JsonSerializer.Serialize(ownerText.Length == 0 ? set.LeftOut
            : ReadLeftOut(connection.LeftOutJson).Concat(set.LeftOut).ToList());
        await db.SaveChangesAsync(cancel);
        return added.Count;
    }

    private static Card Proposed(int connectionId, int ownerId, Suggestion card) => new()
    {
        ConnectionId = connectionId,
        OwnerId = ownerId,
        Places = [new CardPlace { UserId = ownerId }],
        State = CardState.Proposed,
        ReviewJson = JsonSerializer.Serialize(new CardReview(card.Original, card.Questions, card.Assumptions, card.Warnings)),
        Versions = [new CardVersion { DefinitionJson = card.Definition.ToJson() }],
    };

    public async Task<(List<ProposedCard> Cards, List<LeftOut> LeftOut)> PendingAsync()
    {
        var me = await EditorAsync();
        var id = (await connections.CurrentAsync())?.Id;
        await using var db = await factory.CreateDbContextAsync();
        var cards = await Access.Own(db, me).AsNoTracking().Include(c => c.Versions)
            .Where(c => c.State == CardState.Proposed || c.DraftReviewJson != null).OrderBy(c => c.Id).ToListAsync();
        var leftOut = await db.Connections.AsNoTracking().Where(c => c.Id == id).Select(c => c.LeftOutJson).FirstOrDefaultAsync();
        var topics = new Dictionary<int, List<BusinessEntity>>();
        foreach (var connection in cards.Select(c => c.ConnectionId).Distinct())
            topics[connection] = (await connections.ProfileAsync(connection))?.Entities ?? [];
        return (cards.Select(c =>
        {
            var card = Read(c);
            return card with { Topic = topics[c.ConnectionId].Find(t => t.Tables.Contains(card.Definition.Source))?.Name ?? "" };
        }).ToList(), ReadLeftOut(leftOut));
    }

    public const int MostFirst = 3, MostOfOneTopic = 2;

    /// <summary>New cards that can be approved as they are: nothing to answer and nothing to warn about.</summary>
    public static List<ProposedCard> Confident(IEnumerable<ProposedCard> cards) =>
        cards.Where(c => !c.WasLive && Open(c) is null && c.Review.Warnings.Count == 0)
            .GroupBy(c => c.Topic.Length > 0 ? c.Topic : $"card {c.Id}").SelectMany(g => g.Take(MostOfOneTopic))
            .OrderBy(c => c.Id).Take(MostFirst).ToList();

    /// <summary>
    /// The cards in the order to offer them: money at risk, late work, then the rest as the AI gave them. One about a
    /// table that has not been used for a year comes after all others.
    /// </summary>
    public static List<Suggestion> Ordered(IEnumerable<Suggestion> cards, IEnumerable<AnalysedTable> tables, DateOnly today)
    {
        // A due date can be in the future.
        var newest = tables.Where(t => t.Newest is not null).ToDictionary(t => t.Name, t => t.Newest!.Value < today ? t.Newest.Value : today);
        var old = newest.Count == 0 ? default : newest.Values.Max().AddYears(-1);
        return cards.OrderBy(c => newest.TryGetValue(c.Definition.Source, out var date) && date < old)
            .ThenBy(c => CardSuggester.Value(c.Definition.Category)).ToList();
    }

    // Empty on a connection saved before ideas were kept.
    private static List<LeftOut> ReadLeftOut(string? json) =>
        string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<List<LeftOut>>(json)!;

    private static ProposedCard Read(Card card) => new(card.Id,
        CardDefinition.Parse(card.Versions.OrderByDescending(v => v.Id).First().DefinitionJson),
        JsonSerializer.Deserialize<CardReview>(ReviewOf(card))!)
    {
        WasLive = card.Versions.Any(v => v.ConfirmedUtc != default),
    };

    /// <summary>The next question still open, or null. An answer remembered since the card was made counts.</summary>
    public static Question? Open(ProposedCard card) => card.Review.Questions.FirstOrDefault(q => q.Answer is null);

    public async Task<List<ValueOption>> ValuesAsync(int cardId, Question question, CancellationToken cancel = default)
    {
        var work = await OpenAsync(cancel, cardId);
        return await new CardSuggester(work.Database, null!).ValuesAsync(
            work.Structure, work.Analysis.Links, question.Table, question.Column, cancel);
    }

    /// <summary>Saves an answer and applies it to every waiting card that asks the same thing.</summary>
    public async Task AnswerAsync(int cardId, string questionId, List<string> values, Dictionary<string, string> labels)
    {
        var work = await OpenAsync(cardId: cardId);
        var me = await EditorAsync();
        await using var db = await factory.CreateDbContextAsync();
        await WaitingAsync(db, cardId);
        var cards = await Access.Own(db, me).Include(c => c.Versions)
            .Where(c => (c.State == CardState.Proposed || c.DraftReviewJson != null) && c.ConnectionId == work.Connection.Id).ToListAsync();
        var asked = Read(cards.Single(c => c.Id == cardId)).Review.Questions.Single(q => q.Id == questionId);
        var memory = asked.Memory;

        if (memory is { } key)
        {
            var row = await db.Answers.FirstOrDefaultAsync(a => a.ConnectionId == work.Connection.Id &&
                a.Topic == key.Topic && a.ObjectRef == key.Object);
            if (row is null) db.Answers.Add(row = new Answer { ConnectionId = work.Connection.Id, Topic = key.Topic, ObjectRef = key.Object });
            row.AnswerJson = JsonSerializer.Serialize(values);
        }

        var catalog = await work.Database.ReadCatalogAsync();
        foreach (var card in cards)
        {
            var proposed = Read(card);
            var same = proposed.Review.Questions.Where(q =>
                (card.Id == cardId && q.Id == questionId) || (memory is not null && q.Memory == memory)).ToList();
            if (same.Count == 0) continue;
            foreach (var question in same) (question.Answer, question.Labels, question.ByAi) = ([.. values], new(labels), false);

            var warnings = proposed.Review.Warnings;
            if (proposed.Review.Questions.All(q => q.Answer is not null))
            {
                warnings = await new CardSuggester(work.Database, null!).TryRunAsync(
                    new Suggestion(proposed.Definition, proposed.Review.Questions, [], proposed.Review.Original), catalog, work.Context);
            }
            SetReview(card, proposed.Review with { Warnings = warnings });
        }
        await db.SaveChangesAsync();
    }

    /// <summary>Opens the AI's choice again, so the owner can pick other values.</summary>
    public async Task ChangeAnswerAsync(int cardId, string questionId)
    {
        await using var db = await factory.CreateDbContextAsync();
        var card = await WaitingAsync(db, cardId);
        var review = JsonSerializer.Deserialize<CardReview>(ReviewOf(card))!;
        var question = review.Questions.Single(q => q.Id == questionId);
        // What was picked before is ticked again, so only the wrong part needs changing.
        review.Questions[review.Questions.IndexOf(question)] =
            question with { Answer = null, ByAi = false, Suggested = question.Answer ?? question.Suggested };
        SetReview(card, review);
        await db.SaveChangesAsync();
    }

    public async Task<CardPreview> PreviewAsync(ProposedCard card, CancellationToken cancel = default)
    {
        var work = await OpenAsync(cancel, card.Id);
        var definition = CardMapper.Resolve(card.Definition, card.Review.Questions, await work.Database.ReadCatalogAsync(cancel));
        var runner = new CardRunner(work.Database);
        var result = await runner.RunAsync(definition, work.Context, cancel);
        var rows = await runner.RowsAsync(definition, work.Context, cancel);
        var labels = Labels(card);
        return new CardPreview(RuleText.Build(definition, labels),
            definition.Filters.Select(f => RuleText.Condition(f, definition, labels)).ToList(),
            result, rows with { Rows = rows.Rows.Take(5).ToList() }, definition);
    }

    public static Dictionary<string, Dictionary<string, string>> Labels(ProposedCard card)
    {
        var labels = new Dictionary<string, Dictionary<string, string>>();
        foreach (var filter in card.Definition.Filters.SelectMany(f => f.Any ?? [f]))
            if (filter is { Field: { } field, Value: { ValueKind: JsonValueKind.Object } value } &&
                value.TryGetProperty("answer", out var id) &&
                card.Review.Questions.FirstOrDefault(q => q.Id == id.GetString()) is { Labels.Count: > 0 } question)
                labels[field] = question.Labels;
        return labels;
    }

    /// <summary>The only way a suggested card reaches the dashboard.</summary>
    public async Task ConfirmAsync(int cardId)
    {
        var work = await OpenAsync(cardId: cardId);
        await using (var db = await factory.CreateDbContextAsync())
        {
            var card = await WaitingAsync(db, cardId);
            var proposed = Read(card);
            if (Open(proposed) is not null) throw new InvalidOperationException("A question is still open.");
            var definition = CardMapper.Resolve(proposed.Definition, proposed.Review.Questions, await work.Database.ReadCatalogAsync());
            card.Versions.Add(new CardVersion
            {
                DefinitionJson = definition.ToJson(),
                RuleText = RuleText.Build(definition, Labels(proposed)),
                ConfirmedUtc = DateTime.UtcNow,
            });
            card.State = CardState.Confirmed;
            (card.ReviewJson, card.DraftReviewJson) = (ReviewOf(card), null);
            card.KnownValuesJson = await KnownValuesAsync(work, proposed);
            // Once the owner has ordered the cards, a new one goes last.
            var places = db.CardPlaces.Where(p => p.UserId == card.OwnerId);
            var last = await places.Where(p => p.CardId != cardId).MaxAsync(p => (int?)p.SortOrder);
            var place = await places.SingleAsync(p => p.CardId == cardId);
            if (place.SortOrder == 0 && last > 0 && definition.Category != CardCategory.Insight) place.SortOrder = last.Value + 1;
            await db.SaveChangesAsync();
        }
        await dashboard.RefreshCardAsync(cardId);
    }

    private static async Task<string?> KnownValuesAsync(Workspace work, ProposedCard card)
    {
        var suggester = new CardSuggester(work.Database, null!);
        var known = new List<KnownValues>();
        foreach (var question in card.Review.Questions.Where(q => q.Kind == "values"))
        {
            var values = await suggester.ValuesAsync(work.Structure, work.Analysis.Links, question.Table, question.Column);
            known.Add(new KnownValues(question.Table, question.Column,
                values.Select(v => v.Value).Union(question.Answer ?? []).ToList()));
        }
        return known.Count == 0 ? null : JsonSerializer.Serialize(known);
    }

    /// <summary>
    /// Opens a new version of an approved card on the confirm screen, or the one already open. When a new code appeared,
    /// its questions are asked again. The approved version stays in use until the owner approves the new one.
    /// </summary>
    public async Task ReopenAsync(int cardId)
    {
        await using var db = await factory.CreateDbContextAsync();
        var card = await OwnAsync(db, cardId);
        if (card.State == CardState.Proposed || card.DraftReviewJson is not null) return;
        // The last proposal still refers to the answers, where the confirmed version holds their values.
        var proposal = card.Versions.Where(v => v.ConfirmedUtc == default).OrderByDescending(v => v.Id).First();
        card.Versions.Add(new CardVersion { DefinitionJson = proposal.DefinitionJson });

        card.DraftReviewJson = card.ReviewJson;
        if (card.State == CardState.CheckMe)
        {
            var review = JsonSerializer.Deserialize<CardReview>(card.ReviewJson!)!;
            foreach (var question in review.Questions.Where(q => q.Kind == "values")) question.Answer = null;
            SetReview(card, review);
        }
        await db.SaveChangesAsync();
    }

    /// <summary>Gives up an edit. The approved card was never changed.</summary>
    public async Task CancelEditAsync(int cardId)
    {
        await using var db = await factory.CreateDbContextAsync();
        var card = await OwnAsync(db, cardId);
        if (card.DraftReviewJson is null) return;
        var approved = card.Versions.Where(v => v.ConfirmedUtc != default).Max(v => v.Id);
        db.RemoveRange(card.Versions.Where(v => v.Id > approved));
        card.DraftReviewJson = null;
        await db.SaveChangesAsync();
    }

    /// <summary>Takes a card out. A reason puts it on the list of ideas left out.</summary>
    public async Task RemoveAsync(int cardId, string? reason = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        var card = await OwnAsync(db, cardId);
        card.State = CardState.Removed;
        if (reason is not null)
        {
            var connection = await db.Connections.SingleAsync(c => c.Id == card.ConnectionId);
            var leftOut = ReadLeftOut(connection.LeftOutJson);
            leftOut.Add(new LeftOut(Read(card).Definition.Title, reason));
            connection.LeftOutJson = JsonSerializer.Serialize(leftOut);
        }
        await db.SaveChangesAsync();
    }

    /// <summary>Drops the unticked conditions and changes the date that makes an item late. No AI involved.</summary>
    public async Task AdjustAsync(int cardId, IReadOnlySet<int> dropped, string? date)
    {
        var work = await OpenAsync(cardId: cardId);
        await using var db = await factory.CreateDbContextAsync();
        var card = await WaitingAsync(db, cardId);
        var proposed = Read(card);
        var old = proposed.Definition.AgeFrom;
        var filters = proposed.Definition.Filters.Where((_, i) => !dropped.Contains(i)).ToList();
        var definition = proposed.Definition;
        if (old is not null && date is not null && date != old)
        {
            filters = filters.Select(f => f.Field == old ? f with { Field = date } : f).ToList();
            definition = definition with { AgeFrom = date, Detail = definition.Detail.Select(c => c == old ? date : c).ToList() };
        }
        definition = definition with { Filters = filters };

        var catalog = await work.Database.ReadCatalogAsync();
        var warnings = await new CardSuggester(work.Database, null!).TryRunAsync(
            new Suggestion(definition, proposed.Review.Questions, [], proposed.Review.Original), catalog, work.Context);
        card.Versions.Add(new CardVersion { DefinitionJson = definition.ToJson() });
        SetReview(card, proposed.Review with { Warnings = warnings });
        await db.SaveChangesAsync();
    }

    /// <summary>Changes one limit of a card that is waiting. No AI involved.</summary>
    public async Task SetLimitAsync(int cardId, string key, decimal value)
    {
        var work = await OpenAsync(cardId: cardId);
        await using var db = await factory.CreateDbContextAsync();
        var card = await WaitingAsync(db, cardId);
        var proposed = Read(card);
        var definition = Limits.With(proposed.Definition, key, value)
            ?? throw new InvalidOperationException("That number cannot be used.");
        var warnings = await new CardSuggester(work.Database, null!).TryRunAsync(
            new Suggestion(definition, proposed.Review.Questions, [], proposed.Review.Original),
            await work.Database.ReadCatalogAsync(), work.Context);
        card.Versions.Add(new CardVersion { DefinitionJson = definition.ToJson() });
        SetReview(card, proposed.Review with { Warnings = warnings });
        await db.SaveChangesAsync();
    }

    /// <summary>Sends the owner's words and the old proposal back to the AI. The old card stays if nothing better comes.</summary>
    public async Task<bool> ReviseAsync(int cardId, string text, CancellationToken cancel)
    {
        var (suggester, work) = await SuggesterAsync(cancel, cardId);
        await using var db = await factory.CreateDbContextAsync(cancel);
        var card = await WaitingAsync(db, cardId, cancel);
        var set = await suggester.SuggestAsync(work.Payload(), work.Analysis.Links, work.Context,
            await AnswersAsync(db, work.Connection.Id), text, Read(card).Review.Original, cancel);
        if (set.Cards.Count == 0) return false;

        var replacement = Proposed(work.Connection.Id, card.OwnerId, set.Cards[0]);
        SetReview(card, JsonSerializer.Deserialize<CardReview>(replacement.ReviewJson!)!);
        card.Versions.Add(replacement.Versions[0]);
        await db.SaveChangesAsync(cancel);
        return true;
    }

    public async Task<List<string>> DateFieldsAsync(ProposedCard card)
    {
        var work = await OpenAsync(cardId: card.Id);
        return work.Structure.Tables.First(t => t.Name == card.Definition.Source)
            .Columns.Where(c => c.Kind == ColumnKind.Date).Select(c => c.Name).ToList();
    }
}

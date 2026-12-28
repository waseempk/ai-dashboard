using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using AIDashboards.Ai;
using AIDashboards.Core;
using AIDashboards.Data;
using AIDashboards.Db;
using AIDashboards.Db.Sqlite;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AIDashboards.Web.Services;

public sealed record AppPaths(string DataDirectory);

/// <summary>The codes a column held when the owner gave their meaning.</summary>
public sealed record KnownValues(string Table, string Column, List<string> Values);

/// <summary><see cref="Result"/> is the last good one; with a failed <see cref="Status"/> it is from <see cref="RefreshedUtc"/>.</summary>
public sealed record DashboardCard(
    int Id, CardDefinition Definition, string RuleText, int SortOrder,
    ResultStatus Status, string? Message, CardResult? Result, DateTime? RefreshedUtc,
    CardState State = CardState.Confirmed, bool CanReview = false, string Section = "", bool? InRange = null)
{
    /// <summary>The rule, one condition a line.</summary>
    public List<string> Conditions { get; init; } = [];
    /// <summary>False for a card somebody else made and shared.</summary>
    public bool Mine { get; init; } = true;
    public string SharedBy { get; init; } = "";
    /// <summary>False when its owner shared the totals only.</summary>
    public bool HasRows { get; init; } = true;
    /// <summary>The database it reads, named only when there is more than one.</summary>
    public string Database { get; init; } = "";
    /// <summary>Its owner has a new version open that is not approved yet. Only they are told.</summary>
    public bool Editing { get; init; }
    public string DbType { get; init; } = "";
    /// <summary>Today where the business is, and the month its financial year starts.</summary>
    public DateOnly Today { get; init; }
    /// <summary>How many more items there are than about a week ago, by the same rule. Null when that is not known.</summary>
    public long? MoreThanLastWeek { get; init; }
    public int YearStartMonth { get; init; } = 1;
}

/// <summary>A card its owner can share, and who has it now: true with its records, false with the totals only.</summary>
public sealed record ShareRow(int CardId, string Title, Dictionary<int, bool> With);

/// <summary>A card and who owns it, for moving it to somebody else.</summary>
public sealed record OwnedCard(int Id, string Title, int OwnerId, int ConnectionId);

public sealed record CardDates(DateOnly? From, DateOnly? To);

/// <summary>One value of a card, day by day: its count, or its amount in one currency.</summary>
public sealed record CardHistory(string? Currency, bool IsMoney, List<(DateOnly Day, decimal Value)> Days);

public sealed class DashboardService(
    IDbContextFactory<AppDbContext> factory,
    IDataProtectionProvider protection,
    AppPaths paths,
    ILogger<DashboardService> logger,
    ICurrentUser current)
{
    /// <summary>Held only while the app's own data is saved, never while a database is read.</summary>
    private static readonly SemaphoreSlim Writing = new(1, 1);
    private readonly IDataProtector _protector = protection.CreateProtector(ConnectionService.ProtectorPurpose);

    public async Task<bool> HasConnectionAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Connections.AnyAsync();
    }

    /// <summary>Creates the sample business, adds the ready-made cards and runs them. No AI involved.</summary>
    public async Task UseSampleAsync()
    {
        var me = await current.RequireAsync(UserRole.Admin);
        await Writing.WaitAsync();
        try
        {
            await using var db = await factory.CreateDbContextAsync();
            if (await db.Connections.AnyAsync()) return;

            var file = Path.Combine(paths.DataDirectory, "sample-business.db");
            SampleData.Create(file, Today());

            var connection = new Connection { Name = "Sample business", DbType = "sqlite", ProtectedSettings = _protector.Protect(file) };
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.Connections.Add(connection);
            Audit.Add(db, me, AuditKind.Databases, "Added the sample business");
            await db.SaveChangesAsync();

            var order = 0;
            foreach (var card in SampleData.Cards())
            {
                db.Cards.Add(new Card
                {
                    ConnectionId = connection.Id,
                    State = CardState.Confirmed,
                    OwnerId = me.Id,
                    // The same number for all, so urgency decides until the user reorders.
                    Places = [new CardPlace { UserId = me.Id, SortOrder = card.Category == CardCategory.Insight ? ++order : 0 }],
                    Versions =
                    [
                        new CardVersion
                        {
                            DefinitionJson = card.ToJson(),
                            RuleText = RuleText.Build(card, SampleData.Labels),
                            ConfirmedUtc = DateTime.UtcNow,
                        },
                    ],
                });
            }
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        finally
        {
            Writing.Release();
        }
        await RefreshAsync();
    }

    /// <summary>The cards that are read from their database, on every dashboard.</summary>
    private static IQueryable<Card> Live(AppDbContext db) => db.Cards
        .Where(c => c.State == CardState.Confirmed || c.State == CardState.NeedsFix || c.State == CardState.CheckMe);

    private const int TimeoutsUntilPause = 3;

    /// <summary>Cards that took too long every time lately. The timer leaves them alone, to spare the database.</summary>
    private static IQueryable<Card> Paused(AppDbContext db) => Live(db).Where(c => db.Results.Where(r => r.CardId == c.Id)
        .OrderByDescending(r => r.Id).Take(TimeoutsUntilPause).Count(r => r.TimedOut) == TimeoutsUntilPause);

    /// <summary>
    /// When the card that has waited longest was last read, or null when one never was. Reading one card again
    /// must not postpone the others.
    /// </summary>
    public static async Task<DateTime?> OldestRefreshAsync(AppDbContext db, CancellationToken cancel = default)
    {
        var paused = await Paused(db).Select(c => c.Id).ToListAsync(cancel);
        var times = await Live(db).Where(c => !paused.Contains(c.Id))
            .Select(c => db.Results.Where(r => r.CardId == c.Id).Max(r => (DateTime?)r.RefreshedUtc)).ToListAsync(cancel);
        return times.Contains(null) ? null : times.Min();
    }

    /// <summary>Reads every card of every database again.</summary>
    public Task RefreshAsync(CancellationToken cancel = default) => RefreshAsync(null, false, cancel);

    /// <summary>The same for the timer, without the cards that keep taking too long.</summary>
    public Task RefreshTimedAsync(CancellationToken cancel = default) => RefreshAsync(null, true, cancel);

    /// <summary>Reads one card again, after it was approved or changed. The others keep their value and its time.</summary>
    public Task RefreshCardAsync(int cardId, CancellationToken cancel = default) => RefreshAsync(cardId, false, cancel);

    /// <summary>What may happen at once in one database, whoever asked for it.</summary>
    private sealed class Lane
    {
        public readonly SemaphoreSlim Whole = new(1, 1);
        public readonly SemaphoreSlim Queries = new(2, 2);
    }

    private static readonly ConcurrentDictionary<int, Lane> Lanes = new();

    /// <param name="Version">The version that was read. A result for an older one is thrown away.</param>
    private sealed record Reading(int CardId, int Version, CardResultRow Row, CardState State);

    private async Task RefreshAsync(int? only, bool timed, CancellationToken cancel)
    {
        await using var db = await factory.CreateDbContextAsync(cancel);
        var paused = timed ? await Paused(db).Select(c => c.Id).ToListAsync(cancel) : [];
        var cards = await Live(db).Where(c => (only == null || c.Id == only) && !paused.Contains(c.Id))
            .Select(c => new { c.Id, c.ConnectionId }).ToListAsync(cancel);
        // Side by side, so a slow or missing database does not hold up the others.
        await Task.WhenAll(cards.GroupBy(c => c.ConnectionId)
            .Select(g => RefreshDatabaseAsync(g.Key, g.Select(c => c.Id).ToList(), only is null, cancel)));

        var cutoff = DateTime.UtcNow.AddDays(-90);
        await db.Results.Where(r => r.RefreshedUtc < cutoff).ExecuteDeleteAsync(cancel);
    }

    private async Task RefreshDatabaseAsync(int connectionId, List<int> ids, bool whole, CancellationToken cancel)
    {
        var lane = Lanes.GetOrAdd(connectionId, _ => new Lane());
        // Two full refreshes take turns. A single card does not wait for one.
        if (whole) await lane.Whole.WaitAsync(cancel);
        try
        {
            Connection? connection;
            List<Card> cards;
            await using (var db = await factory.CreateDbContextAsync(cancel))
            {
                connection = await db.Connections.AsNoTracking().SingleOrDefaultAsync(c => c.Id == connectionId, cancel);
                cards = await Live(db).AsNoTracking().Include(c => c.Versions).Where(c => ids.Contains(c.Id)).ToListAsync(cancel);
            }
            if (connection is null || cards.Count == 0) return;
            await SaveAsync(await ReadAsync(connection, cards, lane, cancel), cancel);
        }
        finally
        {
            if (whole) lane.Whole.Release();
        }
    }

    private const string Unread = "Could not read the database.";

    private static Reading Failed(Card card, string message, bool timedOut = false) =>
        new(card.Id, Latest(card).Id, new CardResultRow { CardId = card.Id, Status = ResultStatus.Failed, Message = message, TimedOut = timedOut }, card.State);

    private async Task<Reading[]> ReadAsync(Connection connection, List<Card> cards, Lane lane, CancellationToken cancel)
    {
        Reading[] All(string why) => cards.Select(c => Stamp(Failed(c, why), 0)).ToArray();

        IDatabaseProvider provider;
        CardRunner runner;
        QueryContext context;
        try
        {
            provider = Provider(connection);
            runner = new CardRunner(provider);
            context = new QueryContext(Today(connection.TimeZone), connection.FinancialYearStartMonth);
        }
        catch (CryptographicException)
        {
            return All("The saved connection details cannot be opened. An administrator can type them again under Databases.");
        }

        // Null while the database answers. One failed connection is enough: the other cards are not tried in turn.
        string? lost = null;
        async Task CheckAsync()
        {
            try
            {
                await provider.ReadCatalogAsync(cancel);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                lost = Unread;
            }
        }

        await lane.Queries.WaitAsync(cancel);
        try
        {
            await runner.LoadAsync(cancel);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning("Database {Database} could not be read: {Error}", connection.Id, error.GetType().Name);
            return All(HasNoPassword(connection)
                ? "The password of this database is not saved here. An administrator can type it under Databases." : Unread);
        }
        finally
        {
            lane.Queries.Release();
        }

        var structure = new Lazy<Task<DatabaseStructure>>(() => ((IServerProvider)provider).ReadStructureAsync(cancel));
        return await Task.WhenAll(cards.Select(async card =>
        {
            await lane.Queries.WaitAsync(cancel);
            try
            {
                var timer = Stopwatch.StartNew();
                if (lost is not null) return Stamp(Failed(card, lost), 0);
                var reading = await ReadAsync(card, provider, runner, structure, context, cancel);
                if (reading.Row is { Status: ResultStatus.Failed, TimedOut: false }) await CheckAsync();
                return Stamp(reading, (int)timer.ElapsedMilliseconds);
            }
            finally
            {
                lane.Queries.Release();
            }
        }));
    }

    private static Reading Stamp(Reading reading, int milliseconds)
    {
        (reading.Row.DurationMs, reading.Row.RefreshedUtc) = (milliseconds, DateTime.UtcNow);
        return reading;
    }

    private async Task<Reading> ReadAsync(Card card, IDatabaseProvider provider, CardRunner runner,
        Lazy<Task<DatabaseStructure>> structure, QueryContext context, CancellationToken cancel)
    {
        var row = new CardResultRow { CardId = card.Id, Status = ResultStatus.Ok };
        var state = card.State == CardState.NeedsFix ? CardState.Confirmed : card.State;
        try
        {
            var definition = Current(card);
            var result = await runner.RunAsync(definition, context, cancel);
            if (provider is IServerProvider server)
            {
                try
                {
                    if (card.KnownValuesJson is not null && await NewValueAsync(server, await structure.Value, card, cancel) is { } news)
                    {
                        state = CardState.CheckMe;
                        row.Message = news;
                    }
                    else if (state == CardState.CheckMe) state = CardState.Confirmed;
                    if (result.ItemCount == 0)
                        result = result with { NewestData = await NewestAsync(server, await structure.Value, definition, cancel) };
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    // These are extra checks. The number itself was read.
                    logger.LogWarning("Card {Card} could not be checked: {Error}", card.Id, error.GetType().Name);
                }
            }
            row.ValuesJson = JsonSerializer.Serialize(result, CardDefinition.Json);
        }
        catch (CardInvalidException error)
        {
            // No value is shown: a number from a changed table could be wrong.
            (row.Status, row.Message, state) = (ResultStatus.NeedsFix, error.Message, CardState.NeedsFix);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Only the type: database messages can contain values.
            logger.LogWarning("Card {Card} failed to refresh: {Error}", card.Id, error.GetType().Name);
            return error is TimeoutException ? Failed(card, error.Message, timedOut: true) : Failed(card, Unread);
        }
        return new Reading(card.Id, Latest(card).Id, row, state);
    }

    private async Task SaveAsync(Reading[] readings, CancellationToken cancel)
    {
        await Writing.WaitAsync(cancel);
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancel);
            var ids = readings.Select(r => r.CardId).ToList();
            var cards = await Live(db).Include(c => c.Versions).Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, cancel);
            foreach (var (cardId, version, row, state) in readings)
            {
                // Changed or removed while it was read: the number belongs to a rule that is gone.
                if (!cards.TryGetValue(cardId, out var card) || Latest(card).Id != version) continue;
                card.State = state;
                if (row.TimedOut && await db.Results.Where(r => r.CardId == cardId).OrderByDescending(r => r.Id)
                        .Take(TimeoutsUntilPause - 1).CountAsync(r => r.TimedOut, cancel) == TimeoutsUntilPause - 1)
                    row.Message = "Too slow three times in a row, so timed refresh leaves it out until you press Refresh now.";
                db.Results.Add(row);
            }
            await db.SaveChangesAsync(cancel);
        }
        finally
        {
            Writing.Release();
        }
    }

    /// <param name="range">With a range, cards that have a date are read again for those dates and not saved.</param>
    public async Task<List<DashboardCard>> LoadAsync(CardDates? range = null, CancellationToken cancel = default, int? only = null)
    {
        var me = await current.GetAsync();
        await using var db = await factory.CreateDbContextAsync();
        var places = await db.CardPlaces.AsNoTracking().Where(p => p.UserId == me.Id).ToDictionaryAsync(p => p.CardId, cancel);
        var mine = places.Keys.ToList();
        var allowed = Access.Databases(db, me);
        // Only what was approved. While its owner edits a card, everybody still sees the approved version.
        var cards = await db.Cards.AsNoTracking().Include(c => c.Versions)
            .Where(c => mine.Contains(c.Id) && c.State != CardState.Removed && c.State != CardState.Proposed &&
                        (c.OwnerId != me.Id || allowed.Contains(c.ConnectionId)) &&
                        (only == null || c.Id == only)).ToListAsync();
        var databases = await db.Connections.AsNoTracking().ToDictionaryAsync(c => c.Id, cancel);
        var owners = await db.Users.AsNoTracking()
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName.Length > 0 ? u.DisplayName : u.UserName, cancel);

        var list = new List<DashboardCard>();
        foreach (var card in cards)
        {
            var latest = await db.Results.AsNoTracking().Where(r => r.CardId == card.Id)
                .OrderByDescending(r => r.Id).FirstOrDefaultAsync();
            var version = Latest(card);
            // When the database cannot be reached, the last good value is shown with its own time.
            var shown = latest is { Status: ResultStatus.Failed }
                ? await db.Results.AsNoTracking().Where(r => r.CardId == card.Id && r.Status == ResultStatus.Ok)
                    .OrderByDescending(r => r.Id).FirstOrDefaultAsync()
                : latest;
            var place = places[card.Id];
            var database = databases[card.ConnectionId];
            var weekAgo = await LastWeekAsync(db, card.Id, version.ConfirmedUtc, cancel);
            var result = shown?.ValuesJson is { } json ? JsonSerializer.Deserialize<CardResult>(json, CardDefinition.Json) : null;
            var own = card.OwnerId == me.Id;
            var hasRows = own || place.WithRows;
            list.Add(new DashboardCard(card.Id, Current(card), version.RuleText, place.SortOrder,
                latest?.Status ?? ResultStatus.Ok,
                // The full message names the new value, which is more than a total.
                card.State == CardState.CheckMe && !hasRows ? "A new value appeared. The owner of this card has to say what it means." : latest?.Message,
                result,
                shown is null ? null : DateTime.SpecifyKind(shown.RefreshedUtc, DateTimeKind.Utc),
                card.State, own && me.CanEdit && card.ReviewJson is not null, place.Section)
            {
                Conditions = Conditions(card),
                Mine = own,
                HasRows = hasRows,
                Editing = own && card.DraftReviewJson is not null,
                SharedBy = own ? "" : owners.GetValueOrDefault(card.OwnerId, ""),
                Database = databases.Count > 1 ? database.Name : "",
                DbType = database.DbType,
                Today = Today(database.TimeZone),
                MoreThanLastWeek = HasHistory(Current(card)) && latest?.Status == ResultStatus.Ok ? result?.ItemCount - weekAgo : null,
                YearStartMonth = database.FinancialYearStartMonth,
            });
        }

        if (range is not null)
        {
            // Each database is opened once. Null means it did not answer, so its other cards are not tried.
            var opened = new Dictionary<int, (CardRunner, QueryContext)?>();
            for (var i = 0; i < list.Count; i++)
                if (!HasRange(list[i])) list[i] = list[i] with { InRange = false };
                else
                {
                    var database = databases[cards[i].ConnectionId];
                    if (!opened.TryGetValue(database.Id, out var source))
                        opened[database.Id] = source = await OpenAsync(database, range, cancel);
                    list[i] = await InRangeAsync(list[i], source, cancel);
                }
        }

        return Urgency.Order(list, c => c.Definition.Category, c => c.Result?.OldestItem, c => c.SortOrder,
            c => c.Result is null ? 0 : Display.AtRisk(c.Definition, c.Result)).ToList();
    }

    /// <summary>Things to act on, whose number is a level. Charts and watched cards show their months already.</summary>
    private static bool HasHistory(CardDefinition card) => card.Category != CardCategory.Insight && card.Watch is null;

    private static async Task<long?> LastWeekAsync(AppDbContext db, int cardId, DateTime since, CancellationToken cancel)
    {
        // A reading from long before would be a different comparison than the one the card names.
        var (until, from) = (DateTime.UtcNow.AddDays(-7), DateTime.UtcNow.AddDays(-9));
        var json = await db.Results.AsNoTracking()
            .Where(r => r.CardId == cardId && r.Status == ResultStatus.Ok && r.RefreshedUtc <= until && r.RefreshedUtc >= from && r.RefreshedUtc >= since)
            .OrderByDescending(r => r.RefreshedUtc).Select(r => r.ValuesJson).FirstOrDefaultAsync(cancel);
        return json is null ? null : JsonSerializer.Deserialize<CardResult>(json, CardDefinition.Json)!.ItemCount;
    }

    /// <summary>
    /// The last good reading of each day, from what earlier refreshes saved: no database is read. It starts when the card got
    /// the rule it has now, because numbers of another rule do not compare. A day without a reading keeps the value before it.
    /// </summary>
    public async Task<List<CardHistory>> HistoryAsync(int cardId, CancellationToken cancel = default)
    {
        await RequireOnDashboardAsync(cardId);
        await using var db = await factory.CreateDbContextAsync(cancel);
        var card = await db.Cards.AsNoTracking().Include(c => c.Versions).SingleAsync(c => c.Id == cardId, cancel);
        var definition = Current(card);
        if (!HasHistory(definition)) return [];
        var since = Latest(card).ConfirmedUtc;
        var zone = await db.Connections.Where(c => c.Id == card.ConnectionId).Select(c => c.TimeZone).SingleAsync(cancel);
        DateOnly Day(DateTime utc) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc),
            string.IsNullOrEmpty(zone) ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(zone)));

        // There can be a reading every 15 minutes, so only the last of each day is opened.
        var times = await db.Results.AsNoTracking().Where(r => r.CardId == cardId && r.Status == ResultStatus.Ok && r.RefreshedUtc >= since)
            .Select(r => new { r.Id, r.RefreshedUtc }).ToListAsync(cancel);
        var last = times.GroupBy(r => Day(r.RefreshedUtc)).ToDictionary(g => g.MaxBy(r => r.RefreshedUtc)!.Id, g => g.Key);
        var ids = last.Keys.ToList();
        var results = (await db.Results.AsNoTracking().Where(r => ids.Contains(r.Id)).Select(r => new { r.Id, r.ValuesJson }).ToListAsync(cancel))
            .ToDictionary(r => last[r.Id], r => JsonSerializer.Deserialize<CardResult>(r.ValuesJson!, CardDefinition.Json)!);
        if (results.Count < 2) return [];

        var money = definition.MoneyMeasure();
        var currencies = money is null ? [null] : results.Values.SelectMany(r => r.Summary).Select(s => s.Currency).Distinct().Order().ToList();
        // Nothing owed on any day, so there is nothing to draw.
        return currencies.Select(currency =>
        {
            var days = new List<(DateOnly, decimal)>();
            var value = 0m;
            for (var day = results.Keys.Min(); day <= results.Keys.Max(); day = day.AddDays(1))
            {
                if (results.TryGetValue(day, out var read))
                    value = money is null ? read.ItemCount
                        : read.Summary.FirstOrDefault(s => s.Currency == currency)?.Measures.GetValueOrDefault(money.Name) ?? 0;
                days.Add((day, value));
            }
            return new CardHistory(currency, money is not null, days);
        }).ToList();
    }

    private static List<string> Conditions(Card card)
    {
        var definition = Current(card);
        // Readable names of codes are kept with the answers, which the last proposal refers to.
        var proposal = ProposalOf(card);
        var labels = card.ReviewJson is { } review && proposal is not null
            ? ReviewService.Labels(new ProposedCard(card.Id, CardDefinition.Parse(proposal.DefinitionJson),
                JsonSerializer.Deserialize<CardReview>(review)!))
            : SampleData.Labels;
        return definition.Filters.Select(f => RuleText.Condition(f, definition, labels)).ToList();
    }

    // A watched card compares whole months of its own, so chosen dates do not apply.
    private static bool HasRange(DashboardCard card) =>
        card.Definition.RangeDate() is not null && card.Definition.Watch is null && card.Status != ResultStatus.NeedsFix;

    private async Task<(CardRunner, QueryContext)?> OpenAsync(Connection connection, CardDates range, CancellationToken cancel)
    {
        try
        {
            var runner = new CardRunner(Provider(connection));
            await runner.LoadAsync(cancel);
            return (runner, new QueryContext(Today(connection.TimeZone), connection.FinancialYearStartMonth) { From = range.From, To = range.To });
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning("Database {Database} could not be read: {Error}", connection.Id, error.GetType().Name);
            return null;
        }
    }

    private async Task<DashboardCard> InRangeAsync(DashboardCard card, (CardRunner Runner, QueryContext Context)? source, CancellationToken cancel)
    {
        var failed = card with { InRange = true, Status = ResultStatus.Failed, Message = Unread, Result = null };
        if (source is not { } open) return failed;
        try
        {
            var result = await open.Runner.RunAsync(card.Definition, open.Context, cancel);
            return card with { InRange = true, MoreThanLastWeek = null, Status = ResultStatus.Ok, Message = null, Result = result, RefreshedUtc = DateTime.UtcNow };
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning("Card {Card} failed for a date range: {Error}", card.Id, error.GetType().Name);
            return failed;
        }
    }

    private async Task<(IDatabaseProvider, QueryContext)> OpenAsync(AppDbContext db, int cardId, CardDates? range, CancellationToken cancel)
    {
        var connectionId = await db.Cards.Where(c => c.Id == cardId).Select(c => c.ConnectionId).SingleAsync(cancel);
        var connection = await db.Connections.AsNoTracking().SingleAsync(c => c.Id == connectionId, cancel);
        return (Provider(connection), new QueryContext(Today(connection.TimeZone), connection.FinancialYearStartMonth)
        {
            From = range?.From, To = range?.To,
        });
    }

    /// <summary>The query the saved card becomes. It is built from the definition each time, with no AI.</summary>
    public async Task<string> QueryAsync(int cardId, CardDates? range = null, CancellationToken cancel = default)
    {
        await RequireOnDashboardAsync(cardId, rows: true);
        await using var db = await factory.CreateDbContextAsync(cancel);
        var card = Current(await db.Cards.AsNoTracking().Include(c => c.Versions).SingleAsync(c => c.Id == cardId, cancel));
        var (provider, context) = await OpenAsync(db, cardId, range, cancel);
        var query = new CardCompiler(provider.Dialect, await provider.ReadCatalogAsync(cancel)).Summary(card, context).Query;
        var values = query.Parameters.Select(p => $"-- {p.Key} = {p.Value}");
        return string.Join("\n", values.Prepend(query.Text.Replace(" FROM ", "\nFROM ").Replace(" WHERE ", "\nWHERE ")
            .Replace(" LEFT JOIN ", "\nLEFT JOIN ").Replace(" GROUP BY ", "\nGROUP BY ")));
    }

    /// <summary>A card with its records. They are not read for a person who was given the totals only.</summary>
    public async Task<(DashboardCard Card, DetailRows? Rows, string? Error)?> RowsAsync(int cardId, CardDates? range = null,
        CancellationToken cancel = default)
    {
        var card = (await LoadAsync(range, cancel, cardId)).FirstOrDefault();
        if (card is null) return null;
        if (!card.HasRows) return (card, null, null);

        await using var db = await factory.CreateDbContextAsync(cancel);
        var (provider, context) = await OpenAsync(db, cardId, range, cancel);
        try
        {
            var rows = await new CardRunner(provider).RowsAsync(card.Definition, context, cancel);
            return (card, rows, null);
        }
        catch (CardInvalidException error)
        {
            return (card, null, error.Message);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning("Card {Card} rows failed: {Error}", cardId, error.GetType().Name);
            return (card, null, "Could not read the database.");
        }
    }

    /// <summary>The records of a card as a CSV file, for the same people and dates as on its page.</summary>
    /// <returns>Cut is true when there are more records than the file holds.</returns>
    public async Task<(string Name, byte[] Data, int Rows, bool Cut)> ExportAsync(int cardId, CardDates? range = null, CancellationToken cancel = default)
    {
        await RequireOnDashboardAsync(cardId, rows: true);
        var me = await current.GetAsync();
        if (await RowsAsync(cardId, range, cancel) is not { Rows: { } rows, Card: { } card })
            throw new InvalidOperationException("The records could not be read, so nothing was saved.");
        await using var db = await factory.CreateDbContextAsync(cancel);
        Audit.Add(db, me, AuditKind.Export, $"Saved {rows.Rows.Count:N0} records of \"{card.Definition.Title}\" as CSV");
        await db.SaveChangesAsync(cancel);
        return (Csv.FileName(card.Definition.Title, Today(), rows.Truncated), Csv.Write(rows with { Columns = rows.Columns.Select(Display.Heading).ToList() }), rows.Rows.Count, rows.Truncated);
    }

    /// <summary>Changes one limit of one of the signed-in person's own cards and reads it again. No AI involved.</summary>
    public async Task SetLimitAsync(int cardId, string key, decimal value)
    {
        var me = await current.RequireAsync(UserRole.Editor);
        await using (var db = await factory.CreateDbContextAsync())
        {
            var card = await Access.Own(db, me).Include(c => c.Versions).SingleOrDefaultAsync(c => c.Id == cardId)
                       ?? throw new UnauthorizedAccessException("That card is not yours to change.");
            if (card.DraftReviewJson is not null)
                throw new InvalidOperationException("You are editing this card. Finish or cancel that first.");
            var definition = Limits.With(Current(card), key, value)
                ?? throw new InvalidOperationException("That number cannot be used.");

            // The last proposal is what editing starts from, so it takes the new limit too.
            var proposal = ProposalOf(card);
            if (proposal is not null && Limits.With(CardDefinition.Parse(proposal.DefinitionJson), key, value) is { } edited)
                proposal.DefinitionJson = edited.ToJson();
            var labels = card.ReviewJson is { } review && proposal is not null
                ? ReviewService.Labels(new ProposedCard(card.Id, CardDefinition.Parse(proposal.DefinitionJson),
                    JsonSerializer.Deserialize<CardReview>(review)!))
                : SampleData.Labels;
            card.Versions.Add(new CardVersion
            {
                DefinitionJson = definition.ToJson(),
                RuleText = RuleText.Build(definition, labels),
                ConfirmedUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        await RefreshCardAsync(cardId);
    }

    private static async Task<string?> NewValueAsync(
        IServerProvider provider, DatabaseStructure structure, Card card, CancellationToken cancel)
    {
        foreach (var known in JsonSerializer.Deserialize<List<KnownValues>>(card.KnownValuesJson!)!)
        {
            var now = await new CardSuggester(provider, null!).ValuesAsync(structure, [], known.Table, known.Column, cancel);
            var fresh = now.Select(v => v.Value).Except(known.Values).Take(3).ToList();
            if (fresh.Count > 0)
                return $"A new value appeared in {RuleText.Words(known.Column)}: {string.Join(", ", fresh)}. Say what it means.";
        }
        return null;
    }

    /// <summary>The newest date among recent rows, to tell "nothing is waiting" from "nothing new arrives".</summary>
    private static async Task<DateOnly?> NewestAsync(
        IServerProvider provider, DatabaseStructure structure, CardDefinition card, CancellationToken cancel)
    {
        var table = structure.Tables.FirstOrDefault(t => t.Name == card.Source);
        if (table is null || card.AgeFrom is not { } column || table.Columns.All(c => c.Name != column)) return null;
        var query = QueryGuard.Check(new SampleCompiler(provider.Dialect).Rows(table, [column]), provider.Dialect);
        var rows = await provider.ExecuteAsync(query, TimeSpan.FromSeconds(10), cancel);
        return rows.Rows.Select(r => r[0] is string { Length: >= 10 } text &&
                DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", out var date) ? date : (DateOnly?)null)
            .Max();
    }

    public async Task<int> RefreshMinutesAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Connections.Select(c => (int?)c.RefreshMinutes).MaxAsync() ?? 0;
    }

    public async Task SetRefreshMinutesAsync(int minutes)
    {
        var me = await current.RequireAsync(UserRole.Admin);
        await using var db = await factory.CreateDbContextAsync();
        await db.Connections.ExecuteUpdateAsync(c => c.SetProperty(x => x.RefreshMinutes, minutes));
        Audit.Add(db, me, AuditKind.Databases, minutes == 0 ? "Turned timed refresh off" : $"Set timed refresh to every {minutes} minutes");
        await db.SaveChangesAsync();
    }

    private async Task RequireOnDashboardAsync(int cardId, bool rows = false)
    {
        var me = await current.GetAsync();
        await using var db = await factory.CreateDbContextAsync();
        var allowed = Access.Databases(db, me);
        if (!await db.Cards.AnyAsync(c => c.Id == cardId && c.Places.Any(p => p.UserId == me.Id && (!rows || p.WithRows || c.OwnerId == me.Id)) &&
                                          (c.OwnerId != me.Id || allowed.Contains(c.ConnectionId))))
            throw new UnauthorizedAccessException(rows
                ? "This card was not shared with you with its records." : "That card is not on your dashboard.");
    }

    /// <summary>The owner removes the card for everyone. Anybody else only takes it off their own dashboard.</summary>
    public async Task RemoveAsync(int cardId)
    {
        await RequireOnDashboardAsync(cardId);
        var me = await current.GetAsync();
        await using var db = await factory.CreateDbContextAsync();
        var card = await db.Cards.SingleAsync(c => c.Id == cardId);
        if (card.OwnerId == me.Id && me.CanEdit) card.State = CardState.Removed;
        else await db.CardPlaces.Where(p => p.CardId == cardId && p.UserId == me.Id).ExecuteDeleteAsync();
        await db.SaveChangesAsync();
    }

    private static List<string> Names(string? json) =>
        string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<List<string>>(json)!;

    public async Task<List<string>> SectionsAsync()
    {
        var me = await current.GetAsync();
        await using var db = await factory.CreateDbContextAsync();
        return Names(await db.Users.Where(u => u.Id == me.Id).Select(u => u.SectionsJson).FirstOrDefaultAsync());
    }

    public const int SectionNameLength = 40;

    /// <summary>Adds a section, or renames one when <paramref name="old"/> is given. Names are unique.</summary>
    public async Task<bool> SaveSectionAsync(string name, string? old = null)
    {
        name = name.Trim();
        if (name.Length > SectionNameLength) name = name[..SectionNameLength];
        var sections = await SectionsAsync();
        if (name.Length == 0 || sections.Any(s => s != old && s.Equals(name, StringComparison.OrdinalIgnoreCase))) return false;

        var me = await current.GetAsync();
        await using var db = await factory.CreateDbContextAsync();
        var at = old is null ? -1 : sections.IndexOf(old);
        if (at < 0) sections.Add(name);
        else
        {
            sections[at] = name;
            await db.CardPlaces.Where(p => p.UserId == me.Id && p.Section == old)
                .ExecuteUpdateAsync(p => p.SetProperty(x => x.Section, name));
        }
        await SaveSectionsAsync(db, me.Id, sections);
        return true;
    }

    private static Task SaveSectionsAsync(AppDbContext db, int userId, List<string> sections)
    {
        var json = JsonSerializer.Serialize(sections);
        return db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(u => u.SetProperty(x => x.SectionsJson, json));
    }

    /// <summary>The cards of a removed section stay on the dashboard, without a section.</summary>
    public async Task RemoveSectionAsync(string name)
    {
        var sections = await SectionsAsync();
        sections.Remove(name);
        var me = await current.GetAsync();
        await using var db = await factory.CreateDbContextAsync();
        await db.CardPlaces.Where(p => p.UserId == me.Id && p.Section == name)
            .ExecuteUpdateAsync(p => p.SetProperty(x => x.Section, ""));
        await SaveSectionsAsync(db, me.Id, sections);
    }

    private async Task SaveOrderAsync(List<int> order, string? section = null)
    {
        var me = await current.GetAsync();
        await using var db = await factory.CreateDbContextAsync();
        var places = await db.CardPlaces.Where(p => p.UserId == me.Id && order.Contains(p.CardId)).ToListAsync();
        foreach (var place in places)
        {
            place.SortOrder = order.IndexOf(place.CardId) + 1;
            if (section is not null) place.Section = section;
        }
        await db.SaveChangesAsync();
    }

    /// <summary>Puts a card at a place in a section.</summary>
    public async Task PlaceAsync(int cardId, string section, int index)
    {
        var all = await LoadAsync();
        if (all.All(c => c.Id != cardId)) return;
        if (section.Length > 0 && !(await SectionsAsync()).Contains(section)) return;

        var order = all.Where(c => c.Section == section && c.Id != cardId).Select(c => c.Id).ToList();
        order.Insert(Math.Clamp(index, 0, order.Count), cardId);
        await SaveOrderAsync(order, section);
    }

    /// <summary>Forgets this person's order, so red cards come first again.</summary>
    public async Task SortByColourAsync()
    {
        var me = await current.GetAsync();
        var shown = (await LoadAsync()).Where(c => c.Definition.Category != CardCategory.Insight).Select(c => c.Id).ToList();
        await using var db = await factory.CreateDbContextAsync();
        await db.CardPlaces.Where(p => p.UserId == me.Id && shown.Contains(p.CardId))
            .ExecuteUpdateAsync(p => p.SetProperty(x => x.SortOrder, 0));
    }

    /// <summary>Moves a card one place among the cards of its own section.</summary>
    public async Task MoveAsync(int cardId, int by)
    {
        var all = await LoadAsync();
        var moving = all.FirstOrDefault(c => c.Id == cardId);
        if (moving is null) return;
        var insight = moving.Definition.Category == CardCategory.Insight;
        var order = all.Where(c => c.Section == moving.Section && (c.Definition.Category == CardCategory.Insight) == insight)
            .Select(c => c.Id).ToList();
        var from = order.IndexOf(cardId);
        var to = Math.Clamp(from + by, 0, order.Count - 1);
        order.RemoveAt(from);
        order.Insert(to, cardId);
        await SaveOrderAsync(order);
    }

    /// <summary>My approved cards, each with the people who have it.</summary>
    public async Task<List<ShareRow>> ShareRowsAsync()
    {
        var me = await current.RequireAsync(UserRole.Editor);
        await using var db = await factory.CreateDbContextAsync();
        var cards = await Access.Own(db, me).AsNoTracking().Include(c => c.Versions).Include(c => c.Places)
            .Where(c => c.State != CardState.Proposed)
            .OrderBy(c => c.Id).ToListAsync();
        return cards.Select(c => new ShareRow(c.Id, Current(c).Title,
            c.Places.Where(p => p.UserId != me.Id).ToDictionary(p => p.UserId, p => p.WithRows))).ToList();
    }

    /// <summary>
    /// Makes these people, and no others, see each card: true with its records, false with the totals only. A new one lands in a section of the same name as
    /// the owner's, and is then theirs to move. Only the owner's own cards can be shared.
    /// </summary>
    public async Task ShareAsync(IReadOnlyDictionary<int, Dictionary<int, bool>> wanted)
    {
        var me = await current.RequireAsync(UserRole.Editor);
        await using var db = await factory.CreateDbContextAsync();
        var users = await db.Users.Where(u => u.Active && u.Id != me.Id).ToDictionaryAsync(u => u.Id);
        var ids = wanted.Keys.ToList();
        var cards = await Access.Own(db, me).Include(c => c.Places).Include(c => c.Versions).Where(c => ids.Contains(c.Id)).ToListAsync();
        foreach (var card in cards)
        {
            var section = card.Places.FirstOrDefault(p => p.UserId == me.Id)?.Section ?? "";
            void Record(int id, string what) =>
                Audit.Add(db, me, AuditKind.Sharing, $"\"{Current(card).Title}\" with {users[id].UserName}: {what}");
            foreach (var gone in card.Places.Where(p => users.ContainsKey(p.UserId) && !wanted[card.Id].ContainsKey(p.UserId)).ToList())
            {
                db.CardPlaces.Remove(gone);
                Record(gone.UserId, "no longer shared");
            }
            foreach (var (id, withRows) in wanted[card.Id].Where(w => users.ContainsKey(w.Key)))
            {
                var there = card.Places.FirstOrDefault(p => p.UserId == id);
                if (there is null || there.WithRows != withRows) Record(id, withRows ? "totals and records" : "totals");
                if (there is not null)
                {
                    there.WithRows = withRows;
                    continue;
                }
                Place(db, card, users[id], section, withRows);
            }
        }
        await db.SaveChangesAsync();
    }

    /// <summary>Every card with its owner, also those still waiting for approval. Titles only, no numbers.</summary>
    public async Task<List<OwnedCard>> OwnedAsync()
    {
        await current.RequireAsync(UserRole.Admin);
        await using var db = await factory.CreateDbContextAsync();
        var cards = await db.Cards.AsNoTracking().Include(c => c.Versions).Where(c => c.State != CardState.Removed)
            .OrderBy(c => c.Id).ToListAsync();
        return cards.Select(c => new OwnedCard(c.Id, Current(c).Title, c.OwnerId, c.ConnectionId)).ToList();
    }

    /// <summary>
    /// Gives cards to another person who makes cards, all of them or none. They come with their sharing. The old owner
    /// keeps the totals on their dashboard, and the new owner decides about the rest.
    /// </summary>
    /// <returns>Null when done, otherwise why not.</returns>
    public async Task<string?> TransferAsync(IReadOnlyCollection<int> cardIds, int toUserId)
    {
        var me = await current.RequireAsync(UserRole.Admin);
        await using var db = await factory.CreateDbContextAsync();
        var to = await db.Users.SingleOrDefaultAsync(u => u.Id == toUserId);
        if (to is not { Active: true, Role: >= UserRole.Editor }) return "Choose somebody who can sign in and make cards.";
        var cards = await db.Cards.Include(c => c.Places).Include(c => c.Versions)
            .Where(c => cardIds.Contains(c.Id) && c.OwnerId != toUserId && c.State != CardState.Removed).ToListAsync();
        if (cards.Count == 0) return "There is nothing to move.";

        // Otherwise the cards would be hidden from their new owner.
        var allowed = await Access.Databases(db, new Me(to.Id, to.UserName, to.Role)).ToListAsync();
        var missing = cards.Select(c => c.ConnectionId).Distinct().Except(allowed).ToList();
        if (missing.Count > 0)
            return $"{to.UserName} may not use {string.Join(" and ", await db.Connections.Where(c => missing.Contains(c.Id)).Select(c => c.Name).ToListAsync())}. " +
                   "Tick it for them first.";

        var names = await db.Users.ToDictionaryAsync(u => u.Id, u => u.UserName);
        foreach (var card in cards)
        {
            var from = card.OwnerId;
            var old = card.Places.FirstOrDefault(p => p.UserId == from);
            if (old is not null) old.WithRows = false;
            if (card.Places.All(p => p.UserId != to.Id)) Place(db, card, to, old?.Section ?? "", withRows: false);
            card.OwnerId = to.Id;
            Audit.Add(db, me, AuditKind.Sharing, $"Moved \"{Current(card).Title}\" from {names.GetValueOrDefault(from, "nobody")} to {to.UserName}");
        }
        await db.SaveChangesAsync();
        return null;
    }

    /// <summary>Puts a card on somebody's dashboard, in a section of the same name as where it was.</summary>
    private static void Place(AppDbContext db, Card card, AppUser user, string section, bool withRows)
    {
        db.CardPlaces.Add(new CardPlace { CardId = card.Id, UserId = user.Id, Section = section, WithRows = withRows });
        var names = Names(user.SectionsJson);
        if (section.Length > 0 && !names.Contains(section)) user.SectionsJson = JsonSerializer.Serialize(names.Append(section));
    }

    public static DateOnly Today(string timeZone = "") => DateOnly.FromDateTime(string.IsNullOrEmpty(timeZone)
        ? DateTime.Now
        : TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, timeZone));

    /// <summary>The version in use: the last approved one, or the proposal of a card that never was.</summary>
    private static CardVersion Latest(Card card) =>
        card.Versions.OrderByDescending(v => v.ConfirmedUtc != default).ThenByDescending(v => v.Id).First();

    /// <summary>The proposal the version in use was made from. One that is being edited now is newer.</summary>
    private static CardVersion? ProposalOf(Card card) => Latest(card) is var used
        ? card.Versions.Where(v => v.ConfirmedUtc == default && v.Id < used.Id).OrderByDescending(v => v.Id).FirstOrDefault()
        : null;

    private static CardDefinition Current(Card card) => CardDefinition.Parse(Latest(card).DefinitionJson);

    /// <summary>As after restoring a backup on another computer.</summary>
    private bool HasNoPassword(Connection connection) => connection.DbType != "sqlite" &&
        JsonSerializer.Deserialize<ServerSettings>(_protector.Unprotect(connection.ProtectedSettings)) is { User: not null, Password: null or "" };

    private IDatabaseProvider Provider(Connection connection) => connection.DbType == "sqlite"
        ? new SqliteProvider(_protector.Unprotect(connection.ProtectedSettings))
        : DatabaseKinds.Get(connection.DbType).Open(
            JsonSerializer.Deserialize<ServerSettings>(_protector.Unprotect(connection.ProtectedSettings))!, connection.TimeZone);
}

using System.Diagnostics;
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
    /// <summary>The database it reads, named only when there is more than one.</summary>
    public string Database { get; init; } = "";
    public string DbType { get; init; } = "";
}

/// <summary>A card its owner can share, and who has it now.</summary>
public sealed record ShareRow(int CardId, string Title, HashSet<int> With);

public sealed record CardDates(DateOnly? From, DateOnly? To);

public sealed class DashboardService(
    IDbContextFactory<AppDbContext> factory,
    IDataProtectionProvider protection,
    AppPaths paths,
    ILogger<DashboardService> logger,
    ICurrentUser current)
{
    private static readonly SemaphoreSlim Writing = new(1, 1);
    private readonly IDataProtector _protector = protection.CreateProtector("connection-settings");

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

    /// <summary>
    /// When the card that has waited longest was last read, or null when one never was. Reading one card again
    /// must not postpone the others.
    /// </summary>
    public static async Task<DateTime?> OldestRefreshAsync(AppDbContext db, CancellationToken cancel = default)
    {
        var times = await Live(db)
            .Select(c => db.Results.Where(r => r.CardId == c.Id).Max(r => (DateTime?)r.RefreshedUtc)).ToListAsync(cancel);
        return times.Contains(null) ? null : times.Min();
    }

    /// <summary>Reads every card of every database again.</summary>
    public Task RefreshAsync(CancellationToken cancel = default) => RefreshAsync(null, cancel);

    /// <summary>Reads one card again, after it was approved or changed. The others keep their value and its time.</summary>
    public Task RefreshCardAsync(int cardId, CancellationToken cancel = default) => RefreshAsync(cardId, cancel);

    private async Task RefreshAsync(int? only, CancellationToken cancel)
    {
        await Writing.WaitAsync(cancel);
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancel);
            var cards = await Live(db).Include(c => c.Versions).Where(c => only == null || c.Id == only).ToListAsync(cancel);
            var used = cards.Select(c => c.ConnectionId).Distinct().ToList();
            var connections = await db.Connections.Where(c => used.Contains(c.Id)).ToListAsync(cancel);

            foreach (var connection in connections)
            {
                var provider = Provider(connection);
                var runner = new CardRunner(provider);
                DatabaseStructure? structure = null;
                var context = new QueryContext(Today(connection.TimeZone), connection.FinancialYearStartMonth);
                foreach (var card in cards.Where(c => c.ConnectionId == connection.Id))
                {
                    var row = new CardResultRow { CardId = card.Id };
                    var timer = Stopwatch.StartNew();
                    try
                    {
                        var definition = Current(card);
                        var result = await runner.RunAsync(definition, context, cancel);
                        row.Status = ResultStatus.Ok;
                        if (card.State == CardState.NeedsFix) card.State = CardState.Confirmed;

                        if (provider is IServerProvider server)
                        {
                            try
                            {
                                if (card.KnownValuesJson is not null || result.ItemCount == 0)
                                    structure ??= await server.ReadStructureAsync(cancel);
                                if (card.KnownValuesJson is not null && await NewValueAsync(server, structure!, card, cancel) is { } news)
                                {
                                    card.State = CardState.CheckMe;
                                    row.Message = news;
                                }
                                else if (card.State == CardState.CheckMe) card.State = CardState.Confirmed;
                                if (result.ItemCount == 0)
                                    result = result with { NewestData = await NewestAsync(server, structure!, definition, cancel) };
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
                        row.Status = ResultStatus.NeedsFix;
                        row.Message = error.Message;
                        card.State = CardState.NeedsFix;
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        // Only the type: database messages can contain values.
                        logger.LogWarning("Card {Card} failed to refresh: {Error}", card.Id, error.GetType().Name);
                        row.Status = ResultStatus.Failed;
                        row.Message = error is TimeoutException ? error.Message : "Could not read the database.";
                    }
                    row.DurationMs = (int)timer.ElapsedMilliseconds;
                    row.RefreshedUtc = DateTime.UtcNow;
                    db.Results.Add(row);
                }
            }
            await db.SaveChangesAsync(cancel);
            var cutoff = DateTime.UtcNow.AddDays(-90);
            await db.Results.Where(r => r.RefreshedUtc < cutoff).ExecuteDeleteAsync(cancel);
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
        // A card its owner took back to edit is off every dashboard until it is approved again.
        var cards = await db.Cards.AsNoTracking().Include(c => c.Versions)
            .Where(c => mine.Contains(c.Id) && c.State != CardState.Removed && c.State != CardState.Proposed &&
                        (only == null || c.Id == only)).ToListAsync();
        var databases = await db.Connections.AsNoTracking().ToDictionaryAsync(c => c.Id, cancel);
        var owners = await db.Users.AsNoTracking()
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName.Length > 0 ? u.DisplayName : u.UserName, cancel);

        var list = new List<DashboardCard>();
        foreach (var card in cards)
        {
            var latest = await db.Results.AsNoTracking().Where(r => r.CardId == card.Id)
                .OrderByDescending(r => r.Id).FirstOrDefaultAsync();
            var version = card.Versions.OrderByDescending(v => v.Id).First();
            // When the database cannot be reached, the last good value is shown with its own time.
            var shown = latest is { Status: ResultStatus.Failed }
                ? await db.Results.AsNoTracking().Where(r => r.CardId == card.Id && r.Status == ResultStatus.Ok)
                    .OrderByDescending(r => r.Id).FirstOrDefaultAsync()
                : latest;
            var place = places[card.Id];
            var database = databases[card.ConnectionId];
            var own = card.OwnerId == me.Id;
            list.Add(new DashboardCard(card.Id, Current(card), version.RuleText, place.SortOrder,
                latest?.Status ?? ResultStatus.Ok, latest?.Message,
                shown?.ValuesJson is { } json ? JsonSerializer.Deserialize<CardResult>(json, CardDefinition.Json) : null,
                shown is null ? null : DateTime.SpecifyKind(shown.RefreshedUtc, DateTimeKind.Utc),
                card.State, own && me.CanEdit && card.ReviewJson is not null, place.Section)
            {
                Conditions = Conditions(card),
                Mine = own,
                SharedBy = own ? "" : owners.GetValueOrDefault(card.OwnerId, ""),
                Database = databases.Count > 1 ? database.Name : "",
                DbType = database.DbType,
            });
        }

        if (range is not null)
            for (var i = 0; i < list.Count; i++)
                list[i] = await InRangeAsync(db, list[i], range, cancel);

        return Urgency.Order(list, c => c.Definition.Category, c => c.Result?.OldestItem, c => c.SortOrder,
            c => c.Result is null ? 0 : Display.AtRisk(c.Definition, c.Result)).ToList();
    }

    private static List<string> Conditions(Card card)
    {
        var definition = Current(card);
        // Readable names of codes are kept with the answers, which the last proposal refers to.
        var proposal = card.Versions.Where(v => v.ConfirmedUtc == default).OrderByDescending(v => v.Id).FirstOrDefault();
        var labels = card.ReviewJson is { } review && proposal is not null
            ? ReviewService.Labels(new ProposedCard(card.Id, CardDefinition.Parse(proposal.DefinitionJson),
                JsonSerializer.Deserialize<CardReview>(review)!))
            : SampleData.Labels;
        return definition.Filters.Select(f => RuleText.Condition(f, definition, labels)).ToList();
    }

    private async Task<DashboardCard> InRangeAsync(AppDbContext db, DashboardCard card, CardDates range, CancellationToken cancel)
    {
        // A watched card compares whole months of its own, so chosen dates do not apply.
        if (card.Definition.RangeDate() is null || card.Definition.Watch is not null || card.Status == ResultStatus.NeedsFix)
            return card with { InRange = false };
        try
        {
            var (provider, context) = await OpenAsync(db, card.Id, range, cancel);
            var result = await new CardRunner(provider).RunAsync(card.Definition, context, cancel);
            return card with { InRange = true, Status = ResultStatus.Ok, Message = null, Result = result, RefreshedUtc = DateTime.UtcNow };
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogWarning("Card {Card} failed for a date range: {Error}", card.Id, error.GetType().Name);
            return card with { InRange = true, Status = ResultStatus.Failed, Message = "Could not read the database.", Result = null };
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
        await RequireOnDashboardAsync(cardId);
        await using var db = await factory.CreateDbContextAsync(cancel);
        var card = Current(await db.Cards.AsNoTracking().Include(c => c.Versions).SingleAsync(c => c.Id == cardId, cancel));
        var (provider, context) = await OpenAsync(db, cardId, range, cancel);
        var query = new CardCompiler(provider.Dialect, await provider.ReadCatalogAsync(cancel)).Summary(card, context).Query;
        var values = query.Parameters.Select(p => $"-- {p.Key} = {p.Value}");
        return string.Join("\n", values.Prepend(query.Text.Replace(" FROM ", "\nFROM ").Replace(" WHERE ", "\nWHERE ")
            .Replace(" LEFT JOIN ", "\nLEFT JOIN ").Replace(" GROUP BY ", "\nGROUP BY ")));
    }

    public async Task<(DashboardCard Card, DetailRows? Rows, string? Error)?> RowsAsync(int cardId, CardDates? range = null,
        CancellationToken cancel = default)
    {
        var card = (await LoadAsync(range, cancel, cardId)).FirstOrDefault();
        if (card is null) return null;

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

    /// <summary>Changes one limit of one of the signed-in person's own cards and reads it again. No AI involved.</summary>
    public async Task SetLimitAsync(int cardId, string key, decimal value)
    {
        var me = await current.RequireAsync(UserRole.Editor);
        await using (var db = await factory.CreateDbContextAsync())
        {
            var card = await db.Cards.Include(c => c.Versions)
                           .SingleOrDefaultAsync(c => c.Id == cardId && c.OwnerId == me.Id && c.State != CardState.Removed)
                       ?? throw new UnauthorizedAccessException("That card is not yours to change.");
            var definition = Limits.With(Current(card), key, value)
                ?? throw new InvalidOperationException("That number cannot be used.");

            // The last proposal is what editing starts from, so it takes the new limit too.
            var proposal = card.Versions.Where(v => v.ConfirmedUtc == default).OrderByDescending(v => v.Id).FirstOrDefault();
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
        await current.RequireAsync(UserRole.Admin);
        await using var db = await factory.CreateDbContextAsync();
        await db.Connections.ExecuteUpdateAsync(c => c.SetProperty(x => x.RefreshMinutes, minutes));
    }

    private async Task RequireOnDashboardAsync(int cardId)
    {
        var me = await current.GetAsync();
        await using var db = await factory.CreateDbContextAsync();
        if (!await db.CardPlaces.AnyAsync(p => p.UserId == me.Id && p.CardId == cardId))
            throw new UnauthorizedAccessException("That card is not on your dashboard.");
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
        var cards = await db.Cards.AsNoTracking().Include(c => c.Versions).Include(c => c.Places)
            .Where(c => c.OwnerId == me.Id && c.State != CardState.Removed && c.State != CardState.Proposed)
            .OrderBy(c => c.Id).ToListAsync();
        return cards.Select(c => new ShareRow(c.Id, Current(c).Title,
            c.Places.Where(p => p.UserId != me.Id).Select(p => p.UserId).ToHashSet())).ToList();
    }

    /// <summary>
    /// Makes these people, and no others, see each card. A new one lands in a section of the same name as
    /// the owner's, and is then theirs to move. Only the owner's own cards can be shared.
    /// </summary>
    public async Task ShareAsync(IReadOnlyDictionary<int, HashSet<int>> wanted)
    {
        var me = await current.RequireAsync(UserRole.Editor);
        await using var db = await factory.CreateDbContextAsync();
        var users = await db.Users.Where(u => u.Active && u.Id != me.Id).ToDictionaryAsync(u => u.Id);
        var ids = wanted.Keys.ToList();
        var cards = await db.Cards.Include(c => c.Places)
            .Where(c => ids.Contains(c.Id) && c.OwnerId == me.Id && c.State != CardState.Removed).ToListAsync();
        foreach (var card in cards)
        {
            var section = card.Places.FirstOrDefault(p => p.UserId == me.Id)?.Section ?? "";
            db.CardPlaces.RemoveRange(card.Places.Where(p => users.ContainsKey(p.UserId) && !wanted[card.Id].Contains(p.UserId)));
            foreach (var id in wanted[card.Id].Where(id => users.ContainsKey(id) && card.Places.All(p => p.UserId != id)))
            {
                db.CardPlaces.Add(new CardPlace { CardId = card.Id, UserId = id, Section = section });
                var names = Names(users[id].SectionsJson);
                if (section.Length > 0 && !names.Contains(section))
                    users[id].SectionsJson = JsonSerializer.Serialize(names.Append(section));
            }
        }
        await db.SaveChangesAsync();
    }

    public static DateOnly Today(string timeZone = "") => DateOnly.FromDateTime(string.IsNullOrEmpty(timeZone)
        ? DateTime.Now
        : TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow, timeZone));

    private static CardDefinition Current(Card card) =>
        CardDefinition.Parse(card.Versions.OrderByDescending(v => v.Id).First().DefinitionJson);

    private IDatabaseProvider Provider(Connection connection) => connection.DbType == "sqlite"
        ? new SqliteProvider(_protector.Unprotect(connection.ProtectedSettings))
        : DatabaseKinds.Get(connection.DbType).Open(
            JsonSerializer.Deserialize<ServerSettings>(_protector.Unprotect(connection.ProtectedSettings))!, connection.TimeZone);
}

using System.Text.Json;
using AIDashboards.Ai;
using AIDashboards.Data;
using AIDashboards.Db;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AIDashboards.Web.Services;

public enum LoginRights { ReadOnly, CanWrite, Administrator }

public sealed record ConnectionInfo(int Id, string Name, string DbType, LoginRights Rights)
{
    public bool CanWrite => Rights != LoginRights.ReadOnly;
}

/// <summary>A saved connection as its form shows it. The password is never part of it.</summary>
/// <param name="Settings">Null when the saved details cannot be opened, as after a move to another computer.</param>
public sealed record ConnectionEdit(
    int Id, string Name, string DbType, ServerSettings? Settings, bool HasPassword, string TimeZone, int YearStartMonth);

/// <summary>The connected databases. Their settings are only ever stored encrypted.</summary>
public sealed class ConnectionService(
    IDbContextFactory<AppDbContext> factory, IDataProtectionProvider protection, ICurrentUser current)
{
    public const string ProtectorPurpose = "connection-settings";
    private readonly IDataProtector _protector = protection.CreateProtector(ProtectorPurpose);

    /// <summary>The databases the signed-in person may use.</summary>
    public async Task<List<ConnectionInfo>> ListAsync()
    {
        var me = await current.GetAsync();
        await using var db = await factory.CreateDbContextAsync();
        var allowed = Access.Databases(db, me);
        return await db.Connections.AsNoTracking().Where(c => allowed.Contains(c.Id)).OrderBy(c => c.Id)
            .Select(c => new ConnectionInfo(c.Id, c.Name, c.DbType, c.ServerAdministrator ? LoginRights.Administrator
                : c.CanWrite ? LoginRights.CanWrite : LoginRights.ReadOnly)).ToListAsync();
    }

    /// <summary>A built-in reader role on SQL Server counts as reading: it cannot change any table.</summary>
    public static LoginRights RightsOf(WriteCheckResult check) => check.IsAdministrator ? LoginRights.Administrator
        : check.CanWrite && !check.OnlyBuiltInRoleSchemas ? LoginRights.CanWrite : LoginRights.ReadOnly;

    /// <summary>What has to be typed before a server administrator's login is used: the name of the database.</summary>
    public static bool Confirmed(LoginRights rights, ServerSettings settings, string? typed) =>
        rights != LoginRights.Administrator || settings.Database.Equals(typed?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static void Require(LoginRights rights, ServerSettings settings, string? typed)
    {
        if (!Confirmed(rights, settings, typed))
            throw new InvalidOperationException("This login is a server administrator. Type the name of the database to use it anyway.");
    }

    private static void SetRights(Connection connection, LoginRights rights) =>
        (connection.CanWrite, connection.ServerAdministrator, connection.RightsCheckedUtc) =
        (rights != LoginRights.ReadOnly, rights == LoginRights.Administrator, DateTime.UtcNow);

    private static string Describe(LoginRights rights) => rights switch
    {
        LoginRights.Administrator => "is a server administrator",
        LoginRights.CanWrite => "can change data",
        _ => "can only read",
    };

    private static readonly TimeSpan RightsAge = TimeSpan.FromDays(1), CheckLimit = TimeSpan.FromSeconds(30);

    /// <summary>
    /// For the timer: asks each server again what the login may do, once a day, because somebody can give it more rights
    /// later. A server that does not answer is asked again the next time.
    /// </summary>
    public async Task RecheckRightsAsync(DateTime nowUtc, CancellationToken cancel = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancel);
        var before = nowUtc - RightsAge;
        var due = await db.Connections.AsNoTracking()
            .Where(c => c.DbType != "sqlite" && (c.RightsCheckedUtc == null || c.RightsCheckedUtc < before)).ToListAsync(cancel);
        var found = await Task.WhenAll(due.Select(async connection =>
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(CheckLimit);
            try
            {
                return (connection, Check: (WriteCheckResult?)await Provider(connection).CheckWriteAsync(limit.Token));
            }
            catch (Exception) when (!cancel.IsCancellationRequested)
            {
                return (connection, Check: (WriteCheckResult?)null);
            }
        }));
        foreach (var (asked, check) in found)
        {
            // Edited meanwhile: what was found belongs to the old login.
            if (check is null || await db.Connections.SingleOrDefaultAsync(
                    c => c.Id == asked.Id && c.ProtectedSettings == asked.ProtectedSettings, cancel) is not { } connection) continue;
            var rights = RightsOf(check);
            if ((connection.CanWrite, connection.ServerAdministrator) != (rights != LoginRights.ReadOnly, rights == LoginRights.Administrator))
                Audit.Add(db, new Me(0, "The app", UserRole.Viewer), AuditKind.Databases, $"Found that the login of {connection.Name} now {Describe(rights)}");
            SetRights(connection, rights);
        }
        await db.SaveChangesAsync(cancel);
    }

    /// <summary>The database the signed-in person is working with: their choice, or the first.</summary>
    public async Task<ConnectionInfo?> CurrentAsync()
    {
        var all = await ListAsync();
        var me = await current.GetAsync();
        await using var db = await factory.CreateDbContextAsync();
        var chosen = await db.Users.Where(u => u.Id == me.Id).Select(u => u.ConnectionId).FirstOrDefaultAsync();
        return all.FirstOrDefault(c => c.Id == chosen) ?? all.FirstOrDefault(c => c.DbType != "sqlite") ?? all.FirstOrDefault();
    }

    public async Task SelectAsync(int connectionId)
    {
        var me = await current.RequireAsync(UserRole.Editor);
        await using var db = await factory.CreateDbContextAsync();
        if (!await Access.Databases(db, me).ContainsAsync(connectionId))
            throw new UnauthorizedAccessException("You may not use that database.");
        await db.Users.Where(u => u.Id == me.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.ConnectionId, connectionId));
    }

    /// <summary>Who was let into which database. Administrators are not in it: they may use all.</summary>
    public async Task<HashSet<(int UserId, int ConnectionId)>> AccessAsync()
    {
        await current.RequireAsync(UserRole.Admin);
        await using var db = await factory.CreateDbContextAsync();
        return (await db.ConnectionAccess.AsNoTracking().ToListAsync()).Select(a => (a.UserId, a.ConnectionId)).ToHashSet();
    }

    /// <summary>Lets a person use a database, or stops them. It counts from their next click.</summary>
    public async Task SetAccessAsync(int userId, int connectionId, bool allowed)
    {
        var me = await current.RequireAsync(UserRole.Admin);
        await using var db = await factory.CreateDbContextAsync();
        var there = db.ConnectionAccess.Where(a => a.UserId == userId && a.ConnectionId == connectionId);
        if (await there.SingleOrDefaultAsync() is var row && row is not null == allowed) return;
        if (allowed) db.ConnectionAccess.Add(new ConnectionAccess { UserId = userId, ConnectionId = connectionId });
        else db.ConnectionAccess.Remove(row!);
        var user = await db.Users.Where(u => u.Id == userId).Select(u => u.UserName).SingleAsync();
        var database = await db.Connections.Where(c => c.Id == connectionId).Select(c => c.Name).SingleAsync();
        Audit.Add(db, me, AuditKind.Databases, $"{(allowed ? "Let" : "Stopped")} {user} {(allowed ? "use" : "using")} {database}");
        await db.SaveChangesAsync();
    }

    /// <summary>Saves a tested connection beside the others. The sample business makes way for real data.</summary>
    /// <param name="typed">What the administrator typed to accept a login that can do anything.</param>
    public async Task SaveAsync(string dbType, ServerSettings settings, LoginRights rights, string timeZone, int yearStartMonth, string? typed = null)
    {
        var me = await current.RequireAsync(UserRole.Admin);
        Require(rights, settings, typed);
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        foreach (var sample in await db.Connections.Where(c => c.DbType == "sqlite").Select(c => c.Id).ToListAsync())
            await DeleteAsync(db, sample);

        var names = await db.Connections.Select(c => c.Name).ToListAsync();
        var name = names.Contains(settings.Database) ? $"{settings.Database} on {settings.Server}" : settings.Database;
        var connection = new Connection
        {
            Name = name,
            DbType = DatabaseKinds.Get(dbType).Id,
            ProtectedSettings = _protector.Protect(JsonSerializer.Serialize(settings)),
            TimeZone = timeZone,
            FinancialYearStartMonth = yearStartMonth,
            RefreshMinutes = await db.Connections.Select(c => c.RefreshMinutes).FirstOrDefaultAsync(),
        };
        SetRights(connection, rights);
        db.Connections.Add(connection);
        Audit.Add(db, me, AuditKind.Databases, $"Added {name}, with a login that {Describe(rights)}");
        await db.SaveChangesAsync();
        await db.Users.Where(u => u.Id == me.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.ConnectionId, connection.Id));
        await transaction.CommitAsync();
    }

    private ServerSettings? Saved(Connection connection)
    {
        try
        {
            return JsonSerializer.Deserialize<ServerSettings>(_protector.Unprotect(connection.ProtectedSettings));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static async Task<Connection> EditableAsync(AppDbContext db, int id) =>
        await db.Connections.SingleOrDefaultAsync(c => c.Id == id && c.DbType != "sqlite")
        ?? throw new InvalidOperationException("That database is no longer connected.");

    public async Task<ConnectionEdit> EditAsync(int connectionId)
    {
        await current.RequireAsync(UserRole.Admin);
        await using var db = await factory.CreateDbContextAsync();
        var connection = await EditableAsync(db, connectionId);
        var saved = Saved(connection);
        return new ConnectionEdit(connection.Id, connection.Name, connection.DbType, saved is null ? null : saved with { Password = null },
            !string.IsNullOrEmpty(saved?.Password), connection.TimeZone, connection.FinancialYearStartMonth);
    }

    /// <summary>
    /// What was typed, with the saved password when none was. Null when the password has to be typed again: the saved
    /// one only goes to the server, port and login it was given for, with the server's identity checked as before.
    /// </summary>
    public static ServerSettings? WithSavedPassword(ServerSettings typed, ServerSettings? saved)
    {
        if (typed.User is null || !string.IsNullOrEmpty(typed.Password)) return typed;
        var same = saved is not null && typed.User == saved.User && typed.Port == saved.Port &&
                   typed.Server.Equals(saved.Server, StringComparison.OrdinalIgnoreCase) &&
                   (saved.TrustServerCertificate || !typed.TrustServerCertificate);
        return same ? typed with { Password = saved!.Password } : null;
    }

    public async Task<ServerSettings?> CompleteAsync(int connectionId, ServerSettings typed)
    {
        await current.RequireAsync(UserRole.Admin);
        await using var db = await factory.CreateDbContextAsync();
        return WithSavedPassword(typed, Saved(await EditableAsync(db, connectionId)));
    }

    public static bool SamePlace(ServerSettings a, ServerSettings b) => a.Port == b.Port && a.Database == b.Database &&
        a.Server.Equals(b.Server, StringComparison.OrdinalIgnoreCase);

    /// <summary>Changes a connection to tested details. Its cards, links, answers and sharing stay.</summary>
    public async Task UpdateAsync(int connectionId, ServerSettings typed, LoginRights rights, string timeZone, int yearStartMonth,
        string? confirmation = null)
    {
        var me = await current.RequireAsync(UserRole.Admin);
        Require(rights, typed, confirmation);
        await using var db = await factory.CreateDbContextAsync();
        var connection = await EditableAsync(db, connectionId);
        var saved = Saved(connection);
        var was = connection.Name;
        var settings = WithSavedPassword(typed, saved) ?? throw new InvalidOperationException("Type the password again.");
        if (saved is null || !SamePlace(settings, saved))
        {
            var names = await db.Connections.Where(c => c.Id != connectionId).Select(c => c.Name).ToListAsync();
            connection.Name = names.Contains(settings.Database) ? $"{settings.Database} on {settings.Server}" : settings.Database;
            // Leave to send status names was given for what the old database holds.
            db.Answers.RemoveRange(db.Answers.Where(a => a.ConnectionId == connectionId && a.Topic == ShareTopic));
        }
        connection.ProtectedSettings = _protector.Protect(JsonSerializer.Serialize(settings));
        (string Part, bool Changed)[] parts =
        [
            ("server or database", saved is null || !SamePlace(settings, saved)), ("login", settings.User != saved?.User),
            ("password", settings.Password != saved?.Password),
            ("certificate check", settings.TrustServerCertificate != saved?.TrustServerCertificate),
            ($"rights, the login {Describe(rights)}", (rights != LoginRights.ReadOnly, rights == LoginRights.Administrator) != (connection.CanWrite, connection.ServerAdministrator)),
            ("time zone or year start", (timeZone, yearStartMonth) != (connection.TimeZone, connection.FinancialYearStartMonth)),
        ];
        var changed = string.Join(", ", parts.Where(p => p.Changed).Select(p => p.Part));
        Audit.Add(db, me, AuditKind.Databases,
            $"Edited {was}{(was == connection.Name ? "" : $", now {connection.Name}")}: {(changed.Length > 0 ? changed : "nothing changed")}");
        SetRights(connection, rights);
        (connection.TimeZone, connection.FinancialYearStartMonth) = (timeZone, yearStartMonth);
        await db.SaveChangesAsync();
    }

    /// <summary>Forgets a database, with its cards on everyone's dashboard.</summary>
    public async Task RemoveAsync(int connectionId)
    {
        var me = await current.RequireAsync(UserRole.Admin);
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        if (await db.Connections.Where(c => c.Id == connectionId).Select(c => c.Name).SingleOrDefaultAsync() is not { } name) return;
        Audit.Add(db, me, AuditKind.Databases, $"Removed {name} and its cards");
        await db.SaveChangesAsync();
        await DeleteAsync(db, connectionId);
        await transaction.CommitAsync();
    }

    private static async Task DeleteAsync(AppDbContext db, int id)
    {
        var cards = db.Cards.Where(c => c.ConnectionId == id).Select(c => c.Id);
        await db.Results.Where(r => cards.Contains(r.CardId)).ExecuteDeleteAsync();
        await db.CardPlaces.Where(p => cards.Contains(p.CardId)).ExecuteDeleteAsync();
        await db.Set<CardVersion>().Where(v => cards.Contains(v.CardId)).ExecuteDeleteAsync();
        await db.Cards.Where(c => c.ConnectionId == id).ExecuteDeleteAsync();
        await db.Snapshots.Where(s => s.ConnectionId == id).ExecuteDeleteAsync();
        await db.AiCalls.Where(c => c.ConnectionId == id).ExecuteDeleteAsync();
        await db.Answers.Where(a => a.ConnectionId == id).ExecuteDeleteAsync();
        await db.ConnectionAccess.Where(a => a.ConnectionId == id).ExecuteDeleteAsync();
        await db.Connections.Where(c => c.Id == id).ExecuteDeleteAsync();
    }

    private async Task<int> CurrentIdAsync() =>
        await CurrentAsync() is { DbType: not "sqlite" } connection
            ? connection.Id
            : throw new InvalidOperationException("Connect your own database first.");

    private async Task<Connection> CurrentRowAsync(AppDbContext db, CancellationToken cancel = default)
    {
        var id = await CurrentIdAsync();
        return await db.Connections.SingleAsync(c => c.Id == id, cancel);
    }

    public async Task<(AnalysisResult Result, DateTime TakenUtc)?> LatestAnalysisAsync(int? connectionId = null)
    {
        var id = connectionId ?? (await CurrentAsync())?.Id;
        await using var db = await factory.CreateDbContextAsync();
        var snapshot = await db.Snapshots.AsNoTracking().Where(s => s.ConnectionId == id)
            .OrderByDescending(s => s.Id).FirstOrDefaultAsync();
        return snapshot is null
            ? null
            : (JsonSerializer.Deserialize<AnalysisResult>(snapshot.SchemaJson)!,
                DateTime.SpecifyKind(snapshot.TakenUtc, DateTimeKind.Utc));
    }

    /// <summary>Studies the current database. Tables the user added or removed by hand stay that way.</summary>
    public async Task AnalyseAsync(TableChoices? choices, IProgress<AnalysisProgress> progress, CancellationToken cancel)
    {
        await current.RequireAsync(UserRole.Admin);
        await using var db = await factory.CreateDbContextAsync(cancel);
        var connection = await CurrentRowAsync(db, cancel);
        var result = await new SchemaAnalyser(Provider(connection)).RunAsync(choices, progress, cancel);

        db.Snapshots.RemoveRange(db.Snapshots.Where(s => s.ConnectionId == connection.Id));
        db.Snapshots.Add(new SchemaSnapshot
        {
            ConnectionId = connection.Id,
            TakenUtc = DateTime.UtcNow,
            SchemaJson = JsonSerializer.Serialize(result),
            Fingerprint = result.Fingerprint,
        });
        await db.SaveChangesAsync(cancel);
    }

    /// <summary>Studies the database again with the tables chosen the way they were: for the topics, or by score.</summary>
    public async Task StudyAgainAsync(IProgress<AnalysisProgress> progress, CancellationToken cancel) =>
        await AnalyseAsync(await ChoicesAsync(false), progress, cancel);

    /// <summary>Studies the tables of the topics that are ticked in the saved profile.</summary>
    public async Task StudyTopicsAsync(CancellationToken cancel) =>
        await AnalyseAsync(await ChoicesAsync(true), new Progress<AnalysisProgress>(), cancel);

    /// <summary>Makes a table into a topic and studies it with what it points to.</summary>
    public async Task AddTopicAsync(string name, string table, CancellationToken cancel)
    {
        await current.RequireAsync(UserRole.Admin);
        if (await ProfileAsync() is not { } profile || !profile.Entities.Any(e => e.Use))
        {
            // Without topics the tables are chosen by score, and one topic must not replace all of them.
            await SetChosenAsync(table, true);
            await StudyAgainAsync(new Progress<AnalysisProgress>(), cancel);
            return;
        }
        profile.Add(name, table);
        await SaveProfileAsync(profile);
        await StudyTopicsAsync(cancel);
    }

    /// <summary>In words for the owner, or null for a table that is used.</summary>
    public static string? WhyNotUsed(AnalysedTable table, AnalysisResult analysis, BusinessProfile? profile)
    {
        if (table.Chosen) return null;
        if (table.ChosenByUser == false && !analysis.MarkedBySetup) return "Turned off by hand";
        if (table.LeftOut is not null) return table.LeftOut;
        var topics = profile?.Entities.Where(e => e.Tables.Contains(table.Name)).ToList() ?? [];
        if (topics.Any(e => e.Use)) return "There was no room: the most important tables of each topic are used";
        if (topics.Count > 0) return $"Belongs to \"{topics[0].Name}\", which is not ticked";
        return analysis.MarkedBySetup || analysis.Tables.Any(t => t.ForTopic) ? "Not part of a ticked topic" : "Other tables looked more important";
    }

    private async Task<TableChoices> ChoicesAsync(bool forTopics)
    {
        var last = (await LatestAnalysisAsync())?.Result ?? new AnalysisResult();
        var (tables, marked) = (last.Tables, last.MarkedBySetup);
        var topics = forTopics || marked || tables.Any(t => t.ForTopic)
            ? (await ProfileAsync())?.Entities.Where(e => e.Use).ToList() ?? [] : [];
        var byHand = marked && topics.Count > 0 ? [] : tables;

        // A topic added by hand is the later decision about its table.
        var added = topics.Where(e => e.ByHand).SelectMany(e => e.Tables).ToHashSet();
        var removed = byHand.Where(t => t.ChosenByUser == false && !added.Contains(t.Name)).Select(t => t.Name).ToHashSet();
        added.UnionWith(byHand.Where(t => t.ChosenByUser == true).Select(t => t.Name));
        return new TableChoices(added, removed)
        {
            Topics = topics.Select(e => (IReadOnlyList<string>)e.Tables).ToList(),
            Links = topics.Count == 0 ? [] : (await LinksAsync([])).Select(l => (l.FromTable, l.ToTable)).ToList(),
        };
    }

    internal IServerProvider Provider(Connection connection) => DatabaseKinds.Get(connection.DbType).Open(
        JsonSerializer.Deserialize<ServerSettings>(_protector.Unprotect(connection.ProtectedSettings))!, connection.TimeZone);

    private const string LinkTopic = "link", ManualTopic = "manualLink", ShareTopic = "share", ProfileTopic = "profile";

    private static string Key(Link link) => $"{link.FromTable}.{link.FromColumn}>{link.ToTable}.{link.ToColumn}";

    /// <summary>The links to use: what was found, less those the owner rejected, plus those the owner added.</summary>
    public async Task<List<Link>> LinksAsync(IReadOnlyList<Link> found, int? connectionId = null)
    {
        var id = connectionId ?? (await CurrentAsync())?.Id;
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.Answers.AsNoTracking()
            .Where(a => a.ConnectionId == id && (a.Topic == LinkTopic || a.Topic == ManualTopic)).ToListAsync();
        var no = rows.Where(r => r.Topic == LinkTopic && r.AnswerJson.Contains("no")).Select(r => r.ObjectRef).ToHashSet();
        var yes = rows.Where(r => r.Topic == LinkTopic && r.AnswerJson.Contains("yes")).Select(r => r.ObjectRef).ToHashSet();
        var links = found.Where(l => !no.Contains(Key(l)))
            .Select(l => yes.Contains(Key(l)) ? l with { Inferred = false } : l).ToList();
        links.AddRange(rows.Where(r => r.Topic == ManualTopic)
            .Select(r => JsonSerializer.Deserialize<Link>(r.AnswerJson)!)
            .Where(m => !no.Contains(Key(m)) && links.All(l => Key(l) != Key(m))));
        return links;
    }

    /// <summary>Remembers which links the owner kept (true) or rejected.</summary>
    public async Task DecideLinksAsync(IEnumerable<(Link Link, bool Use)> decisions)
    {
        foreach (var (link, use) in decisions)
            await RememberAsync(LinkTopic, Key(link), JsonSerializer.Serialize(new[] { use ? "yes" : "no" }));
    }

    public async Task AddLinkAsync(Link link)
    {
        await RememberAsync(ManualTopic, Key(link), JsonSerializer.Serialize(link));
        await DecideLinksAsync([(link, true)]);
    }

    /// <summary>What the app understands about the current database's business, or null before the first time.</summary>
    public async Task<BusinessProfile?> ProfileAsync(int? connectionId = null)
    {
        var id = connectionId ?? (await CurrentAsync())?.Id;
        await using var db = await factory.CreateDbContextAsync();
        var row = await db.Answers.AsNoTracking().FirstOrDefaultAsync(a => a.ConnectionId == id && a.Topic == ProfileTopic);
        return row is null ? null : JsonSerializer.Deserialize<BusinessProfile>(row.AnswerJson);
    }

    public Task SaveProfileAsync(BusinessProfile profile) =>
        RememberAsync(ProfileTopic, "business", JsonSerializer.Serialize(profile));

    /// <summary>Null until the owner has chosen.</summary>
    public async Task<bool?> SharesValuesAsync(int? connectionId = null)
    {
        var id = connectionId ?? (await CurrentAsync())?.Id;
        await using var db = await factory.CreateDbContextAsync();
        var row = await db.Answers.AsNoTracking().FirstOrDefaultAsync(a => a.ConnectionId == id && a.Topic == ShareTopic);
        return row is null ? null : row.AnswerJson.Contains("yes");
    }

    public Task ShareValuesAsync(bool share) =>
        RememberAsync(ShareTopic, "values", JsonSerializer.Serialize(new[] { share ? "yes" : "no" }),
            share ? "Allowed sending status names to the AI" : "Stopped sending status names to the AI");

    private async Task RememberAsync(string topic, string objectRef, string json, string? audit = null)
    {
        // What the app may send or rely on is the administrator's decision.
        var me = await current.RequireAsync(UserRole.Admin);
        await using var db = await factory.CreateDbContextAsync();
        var connection = await CurrentRowAsync(db);
        if (audit is not null) Audit.Add(db, me, AuditKind.Ai, $"{audit}, for {connection.Name}");
        var row = await db.Answers.FirstOrDefaultAsync(a => a.ConnectionId == connection.Id && a.Topic == topic && a.ObjectRef == objectRef);
        if (row is null) db.Answers.Add(row = new Answer { ConnectionId = connection.Id, Topic = topic, ObjectRef = objectRef });
        row.AnswerJson = json;
        await db.SaveChangesAsync();
    }

    /// <summary>Tables and columns as they are now, for adding a link by hand.</summary>
    public async Task<DatabaseStructure> StructureAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        var connection = await CurrentRowAsync(db);
        return await Provider(connection).ReadStructureAsync();
    }

    /// <summary>The user's own choice of tables, kept with the last analysis.</summary>
    public async Task SetChosenAsync(string table, bool chosen)
    {
        await current.RequireAsync(UserRole.Admin);
        var id = await CurrentIdAsync();
        await using var db = await factory.CreateDbContextAsync();
        var snapshot = await db.Snapshots.Where(s => s.ConnectionId == id).OrderByDescending(s => s.Id).FirstAsync();
        var result = JsonSerializer.Deserialize<AnalysisResult>(snapshot.SchemaJson)!;
        foreach (var item in result.Tables.Where(t => t.Name == table))
        {
            item.Chosen = chosen;
            item.ChosenByUser = chosen;
        }
        snapshot.SchemaJson = JsonSerializer.Serialize(result);
        await db.SaveChangesAsync();
    }
}

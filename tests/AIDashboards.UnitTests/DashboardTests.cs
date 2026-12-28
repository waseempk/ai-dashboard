using System.Text.Json;
using AIDashboards.Ai;
using AIDashboards.Core;
using AIDashboards.Data;
using AIDashboards.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;

namespace AIDashboards.UnitTests;

public sealed class RefreshTimerTests
{
    private static readonly DateTime Now = new(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(0, 100, false)]
    [InlineData(15, 14, false)]
    [InlineData(15, 15, true)]
    [InlineData(1440, 1439, false)]
    public void Is_due_after_the_chosen_time(int minutes, int ago, bool due) =>
        Assert.Equal(due, RefreshTimer.Due(minutes, Now.AddMinutes(-ago), Now));
}

public sealed class CsvTests
{
    [Fact]
    public void Text_cannot_run_as_a_formula_and_numbers_stay_numbers()
    {
        var rows = new DetailRows(["Name", "=Total"],
        [
            ["=1+1", -5.5m], ["+44 20", 1234.5], ["-5", null], ["@SUM(A1)", 7L], ["\t=1", true], ["＝1", "2026-01-31"],
            ["Smith, \"Jo\"", "a\nb"], ["Zoë", "plain"],
        ], false);
        var before = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new("de-DE");
        try
        {
            var data = Csv.Write(rows);
            Assert.Equal([0xEF, 0xBB, 0xBF], data.Take(3).Select(b => (int)b));
            Assert.Equal(string.Join("\r\n",
                "Name,\"'=Total\"", "\"'=1+1\",-5.5", "\"'+44 20\",1234.5", "\"'-5\",", "\"'@SUM(A1)\",7", "\"'\t=1\",True", "\"'＝1\",2026-01-31",
                "\"Smith, \"\"Jo\"\"\",\"a\nb\"", "Zoë,plain", ""), System.Text.Encoding.UTF8.GetString(data[3..]));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
    }

    [Theory]
    [InlineData("Unpaid: 30+ days / EUR", false, "Unpaid-30-days-EUR-2026-06-15.csv")]
    [InlineData("..\\..\\", true, "card-2026-06-15-cut.csv")]
    public void The_file_name_is_safe(string title, bool cut, string name) =>
        Assert.Equal(name, Csv.FileName(title, new DateOnly(2026, 6, 15), cut));
}

/// <summary>The services as the app wires them, over a new app database and a SQL Server test database.</summary>
public sealed class DashboardServiceTests
{
    private sealed class App : IDisposable, IDbContextFactory<AppDbContext>, ICurrentUser
    {
        /// <summary>Who is signed in. The first account is the administrator.</summary>
        public Me Signed { get; set; } = new(1, "admin", UserRole.Admin);
        public Task<Me> GetAsync() => Task.FromResult(Signed);
        public AccountService Accounts { get; }
        private readonly string _folder = Directory.CreateTempSubdirectory("aid-app-").FullName;
        private string _file => Path.Combine(_folder, "app.db");
        public string[] Files(string pattern) => Directory.GetFileSystemEntries(_folder, pattern);

        public SqlServerDatabase Database { get; } = new(withSample: false);
        public ConnectionService Connections { get; }
        public DashboardService Dashboard { get; }
        public ReviewService Reviews { get; }
        public AiSettingsService Ai { get; }
        public BackupService Backups { get; }

        public App()
        {
            var protection = new EphemeralDataProtectionProvider();
            Accounts = new AccountService(this, new LoginThrottle());
            Connections = new ConnectionService(this, protection, this);
            Dashboard = new DashboardService(this, protection, new AppPaths(_folder), NullLogger<DashboardService>.Instance, this);
            Ai = new AiSettingsService(this, protection, this);
            Reviews = new ReviewService(this, Connections, Ai, Dashboard, this);
            Backups = new BackupService(this, protection, new AppPaths(_folder), this);
        }

        public AppDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={_file};Pooling=False").Options);

        public async Task StartAsync()
        {
            Database.Sql("CREATE TABLE Orders (Id int PRIMARY KEY, OrderDate date, Status varchar(10))");
            for (var i = 1; i <= 30; i++)
                Database.Sql($"INSERT INTO Orders VALUES ({i}, DATEADD(day, -{i}, GETDATE()), '{(i % 2 == 0 ? "NEW" : "DONE")}')");
            await using var db = CreateDbContext();
            await AppDatabase.UpgradeAsync(db);
            await Accounts.CreateFirstAsync("admin", "a-test-password");
            await Connections.SaveAsync("sqlserver", Database.Settings(), LoginRights.ReadOnly, "", 1);
            await Connections.AnalyseAsync(null, new Progress<AIDashboards.Db.AnalysisProgress>(), default);
        }

        /// <summary>A suggestion as the AI step leaves it, with its question answered.</summary>
        public async Task<int> ProposeAsync(string title, string table = "Orders", int? connection = null, int owner = 1)
        {
            var definition = new CardDefinition
            {
                Kind = CardKind.Number, Category = CardCategory.WaitingWork, Title = title, Noun = "Orders", Source = table,
                Filters = [new Filter { Field = "Status", Op = "in", Value = JsonSerializer.SerializeToElement(new { answer = "q1" }) }],
                Measures = [new Measure("count", "count", null)], AgeFrom = "OrderDate", Detail = ["Id"],
            };
            var question = new Question
            {
                Id = "q1", Kind = "values", Text = "Which mean waiting?", Table = table, Column = "Status",
                Meaning = "waiting", Answer = ["NEW"],
            };
            await using var db = CreateDbContext();
            var card = new Card
            {
                ConnectionId = connection ?? (await db.Connections.SingleAsync()).Id,
                OwnerId = owner,
                Places = [new CardPlace { UserId = owner }],
                State = CardState.Proposed,
                ReviewJson = JsonSerializer.Serialize(new CardReview(new AiCard(), [question], [], [])),
                Versions = [new CardVersion { DefinitionJson = definition.ToJson() }],
            };
            db.Cards.Add(card);
            await db.SaveChangesAsync();
            return card.Id;
        }

        public async Task<DashboardCard> CardAsync(int id) => (await Dashboard.LoadAsync()).Single(c => c.Id == id);

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(_folder, recursive: true);
            Database.Dispose();
        }
    }

    [SqlServerFact]
    public async Task Cards_can_be_put_into_named_sections_and_links_can_be_refused_or_added()
    {
        using var app = new App();
        await app.StartAsync();
        var first = await app.ProposeAsync("First");
        var second = await app.ProposeAsync("Second");
        await app.Reviews.ConfirmAsync(first);
        await app.Reviews.ConfirmAsync(second);

        // As the upgrade leaves a database that was already connected.
        await using (var db = app.CreateDbContext())
        {
            await db.Users.ExecuteUpdateAsync(u => u.SetProperty(x => x.SectionsJson, ""));
            await db.Connections.ExecuteUpdateAsync(c => c.SetProperty(x => x.LeftOutJson, ""));
        }
        Assert.Empty(await app.Dashboard.SectionsAsync());
        Assert.Empty((await app.Reviews.PendingAsync()).LeftOut);
        Assert.True(await app.Dashboard.SaveSectionAsync("Money"));
        Assert.False(await app.Dashboard.SaveSectionAsync("money"));
        await app.Dashboard.PlaceAsync(second, "Money", 0);
        await app.Dashboard.PlaceAsync(first, "Money", 0);
        Assert.Equal([(first, "Money"), (second, "Money")], (await app.Dashboard.LoadAsync()).Select(c => (c.Id, c.Section)));

        Assert.True(await app.Dashboard.SaveSectionAsync("Cash", "Money"));
        Assert.All(await app.Dashboard.LoadAsync(), c => Assert.Equal("Cash", c.Section));
        await app.Dashboard.RemoveSectionAsync("Cash");
        Assert.All(await app.Dashboard.LoadAsync(), c => Assert.Equal("", c.Section));
        Assert.Empty(await app.Dashboard.SectionsAsync());

        var link = new AIDashboards.Db.Link("Orders", "Id", "Orders", "Id", false);
        await app.Connections.AddLinkAsync(link);
        Assert.Contains(link, await app.Connections.LinksAsync([]));
        await app.Connections.DecideLinksAsync([(link, false)]);
        Assert.Empty(await app.Connections.LinksAsync([link]));

        // Refused stays refused however sure the app is, and confirming takes the doubt away.
        var guess = new AIDashboards.Db.Link("Orders", "CustomerId", "Customers", "Id", true, 100) { Strong = true };
        await app.Connections.DecideLinksAsync([(guess, false)]);
        Assert.Empty(await app.Connections.LinksAsync([guess]));
        await app.Connections.DecideLinksAsync([(guess with { Strong = false }, true)]);
        Assert.False(Assert.Single(await app.Connections.LinksAsync([guess with { Strong = false }])).Doubtful);
    }

    [SqlServerFact]
    public async Task A_date_range_an_edit_and_the_saved_query()
    {
        using var app = new App();
        await app.StartAsync();
        var id = await app.ProposeAsync("Orders waiting");
        await app.Reviews.ConfirmAsync(id);

        // Orders 2, 4, 6, 8 and 10 are new and at most ten days old.
        var today = DateOnly.FromDateTime(DateTime.Today);
        var ranged = Assert.Single(await app.Dashboard.LoadAsync(new CardDates(today.AddDays(-10), today)));
        Assert.Equal((true, 5L), (ranged.InRange, ranged.Result!.ItemCount));
        Assert.Equal(15, (await app.CardAsync(id)).Result!.ItemCount);

        Assert.Contains("SELECT", await app.Dashboard.QueryAsync(id));
        Assert.Equal(["the status is \"NEW\""], (await app.CardAsync(id)).Conditions);

        await app.Reviews.ReopenAsync(id);
        await app.Reviews.ChangeAnswerAsync(id, "q1");
        var editing = Assert.Single((await app.Reviews.PendingAsync()).Cards);
        Assert.True(editing.WasLive);
        Assert.Equal(["NEW"], editing.Review.Questions[0].Suggested);
        await app.Reviews.CancelEditAsync(id);
        Assert.Equal(CardState.Confirmed, (await app.CardAsync(id)).State);
    }

    [SqlServerFact]
    public async Task A_shared_card_is_seen_by_the_chosen_person_and_stays_the_owners()
    {
        using var app = new App();
        await app.StartAsync();
        var id = await app.ProposeAsync("Orders waiting");
        await app.Reviews.ConfirmAsync(id);
        Assert.True(await app.Dashboard.SaveSectionAsync("Orders"));
        await app.Dashboard.PlaceAsync(id, "Orders", 0);

        var admin = app.Signed;
        Assert.Null(await app.Accounts.AddAsync(admin, "Sam", "Sam", "another-password", UserRole.Viewer));
        var sam = (await app.Accounts.ListAsync()).Single(u => u.UserName == "sam");
        var viewer = new Me(sam.Id, "Sam", UserRole.Viewer);

        app.Signed = viewer;
        Assert.Empty(await app.Dashboard.LoadAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Dashboard.QueryAsync(id));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Reviews.ReopenAsync(id));

        app.Signed = admin;
        await app.Dashboard.ShareAsync(new Dictionary<int, Dictionary<int, bool>> { [id] = new() { [sam.Id] = false } });
        app.Signed = viewer;
        var shared = Assert.Single(await app.Dashboard.LoadAsync());
        Assert.Equal((false, false, "Orders"), (shared.Mine, shared.CanReview, shared.Section));
        Assert.Equal(["Orders"], await app.Dashboard.SectionsAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Dashboard.ShareRowsAsync());

        // Totals only: the service refuses the records and the query, for chosen dates too.
        var today = DateOnly.FromDateTime(DateTime.Today);
        foreach (var range in new[] { null, new CardDates(today.AddDays(-10), today) })
        {
            var totals = (await app.Dashboard.RowsAsync(id, range))!.Value;
            Assert.Equal((false, null, null), (totals.Card.HasRows, totals.Rows, totals.Error));
            Assert.NotNull(totals.Card.Result);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Dashboard.QueryAsync(id, range));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Dashboard.ExportAsync(id, range));
        }
        await using (var db = app.CreateDbContext()) await db.Cards.ExecuteUpdateAsync(c => c.SetProperty(x => x.State, CardState.CheckMe));
        Assert.DoesNotContain("Say what", (await app.CardAsync(id)).Message);

        app.Signed = admin;
        Assert.False(Assert.Single(await app.Dashboard.ShareRowsAsync()).With[sam.Id]);
        Assert.Equal(15, (await app.Dashboard.RowsAsync(id))!.Value.Rows!.Rows.Count);
        await app.Dashboard.ShareAsync(new Dictionary<int, Dictionary<int, bool>> { [id] = new() { [sam.Id] = true } });
        app.Signed = viewer;
        Assert.Equal(15, (await app.Dashboard.RowsAsync(id))!.Value.Rows!.Rows.Count);
        Assert.Contains("SELECT", await app.Dashboard.QueryAsync(id));

        // Orders 2, 4, 6, 8 and 10 are at most ten days old.
        var file = await app.Dashboard.ExportAsync(id, new CardDates(today.AddDays(-10), today));
        Assert.Equal((5, false), (file.Rows, file.Cut));
        Assert.Equal($"Orders-waiting-{today:yyyy-MM-dd}.csv", file.Name);
        Assert.Equal(6, System.Text.Encoding.UTF8.GetString(file.Data).Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length);
        app.Signed = admin;
        var said = Assert.Single((await new AuditService(app, app).ListAsync(AuditKind.Export)).Entries);
        Assert.Equal((sam.Id, "Saved 5 records of \"Orders waiting\" as CSV"), (said.UserId, said.What));
        app.Signed = viewer;

        // Taking it off their own dashboard leaves the owner's.
        await app.Dashboard.RemoveAsync(id);
        Assert.Empty(await app.Dashboard.LoadAsync());
        app.Signed = admin;
        Assert.Single(await app.Dashboard.LoadAsync());
    }

    [SqlServerFact]
    public async Task An_editor_uses_only_the_databases_an_administrator_ticked()
    {
        using var app = new App();
        await app.StartAsync();
        var admin = app.Signed;
        var database = (await app.Connections.CurrentAsync())!.Id;
        Assert.Null(await app.Accounts.AddAsync(admin, "Eve", "Eve", "another-password", UserRole.Editor));
        Assert.Null(await app.Accounts.AddAsync(admin, "Sam", "Sam", "another-password", UserRole.Viewer));
        var users = await app.Accounts.ListAsync();
        var editor = new Me(users.Single(u => u.UserName == "eve").Id, "Eve", UserRole.Editor);
        var viewer = new Me(users.Single(u => u.UserName == "sam").Id, "Sam", UserRole.Viewer);

        // A new editor starts with none.
        app.Signed = editor;
        Assert.Empty(await app.Connections.ListAsync());
        Assert.Null(await app.Connections.CurrentAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Connections.SelectAsync(database));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Connections.SetAccessAsync(editor.Id, database, true));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Connections.AccessAsync());
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => app.Reviews.PrepareAsync());
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => app.Connections.StructureAsync());

        app.Signed = admin;
        await app.Connections.SetAccessAsync(editor.Id, database, true);
        await app.Connections.SetAccessAsync(editor.Id, database, true);
        var live = await app.ProposeAsync("Live", owner: editor.Id);
        var waiting = await app.ProposeAsync("Waiting", owner: editor.Id);
        app.Signed = editor;
        await app.Connections.SelectAsync(database);
        Assert.NotNull(await app.Reviews.PrepareAsync());
        await app.Reviews.ConfirmAsync(live);
        await app.Dashboard.ShareAsync(new Dictionary<int, Dictionary<int, bool>> { [live] = new() { [viewer.Id] = false } });

        app.Signed = admin;
        await app.Connections.SetAccessAsync(editor.Id, database, false);
        app.Signed = editor;
        Assert.Null(await app.Connections.CurrentAsync());
        Assert.Empty(await app.Dashboard.LoadAsync());
        Assert.Null(await app.Dashboard.RowsAsync(live));
        Assert.Empty(await app.Dashboard.ShareRowsAsync());
        Assert.Empty((await app.Reviews.PendingAsync()).Cards);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Dashboard.QueryAsync(live));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Dashboard.SetLimitAsync(live, "x", 1));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Dashboard.RemoveAsync(live));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Reviews.ReopenAsync(live));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Reviews.ConfirmAsync(waiting));
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => app.Reviews.PrepareAsync());
        // Sharing is refused by leaving it as it was.
        await app.Dashboard.ShareAsync(new Dictionary<int, Dictionary<int, bool>> { [live] = [] });

        // The person it was shared with keeps it, and it is still refreshed.
        await app.Dashboard.RefreshAsync();
        app.Signed = viewer;
        Assert.Equal(15L, (await app.CardAsync(live)).Result!.ItemCount);

        // Nothing was deleted, so access brings it back. A removed database takes its access along.
        app.Signed = admin;
        await app.Connections.SetAccessAsync(editor.Id, database, true);
        app.Signed = editor;
        Assert.True((await app.CardAsync(live)).Mine);
        Assert.Single((await app.Reviews.PendingAsync()).Cards);
        app.Signed = admin;
        await app.Connections.RemoveAsync(database);
        Assert.Empty(await app.Connections.AccessAsync());

        var name = app.Database.Name;
        var log = new AuditService(app, app);
        var (entries, total) = await log.ListAsync(AuditKind.Databases);
        Assert.Equal(total, entries.Count);
        Assert.Equal([$"Removed {name} and its cards", $"Let eve use {name}", $"Stopped eve using {name}", $"Let eve use {name}"],
            entries.Take(4).Select(e => e.What));
        Assert.Equal((editor.Id, "\"Live\" with sam: totals"), (entries = (await log.ListAsync(userId: editor.Id)).Entries) is [var one] ? (one.UserId, one.What) : default);
        var today = DateOnly.FromDateTime(DateTime.Now);
        Assert.Equal(0, (await log.ListAsync(to: today.AddDays(-1))).Total);
        Assert.Equal((1, true), ((await log.ListAsync(from: today, take: 1)).Entries.Count, (await log.ListAsync(from: today, take: 1)).Total > 1));
        app.Signed = editor;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => log.ListAsync());
    }

    [SqlServerFact]
    public async Task A_login_that_can_do_anything_is_confirmed_by_typing_and_checked_again()
    {
        using var app = new App();
        await app.StartAsync();
        var database = await app.Connections.CurrentAsync();
        Assert.Equal(LoginRights.ReadOnly, database!.Rights);
        var settings = app.Database.Settings();
        foreach (var typed in new[] { null, "", "yes" })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                app.Connections.SaveAsync("sqlserver", settings, LoginRights.Administrator, "", 1, typed));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                app.Connections.UpdateAsync(database.Id, settings, LoginRights.Administrator, "", 1, typed));
        }
        await app.Connections.UpdateAsync(database.Id, settings, LoginRights.Administrator, "", 1, $" {settings.Database.ToUpperInvariant()} ");
        Assert.Equal(LoginRights.Administrator, (await app.Connections.CurrentAsync())!.Rights);

        // Saved as read only, while the tests really sign in as an administrator of the test server.
        await app.Connections.UpdateAsync(database.Id, settings, LoginRights.ReadOnly, "", 1);
        await app.Connections.RecheckRightsAsync(DateTime.UtcNow.AddHours(23));
        Assert.Equal(LoginRights.ReadOnly, (await app.Connections.CurrentAsync())!.Rights);
        await app.Connections.RecheckRightsAsync(DateTime.UtcNow.AddHours(25));
        Assert.Equal(LoginRights.Administrator, (await app.Connections.CurrentAsync())!.Rights);
        var said = (await new AuditService(app, app).ListAsync(AuditKind.Databases)).Entries[0];
        Assert.Equal(("The app", $"Found that the login of {settings.Database} now is a server administrator"), (said.Who, said.What));

        // A server that does not answer keeps what was known.
        await app.Connections.UpdateAsync(database.Id, settings with { Server = "127.0.0.1", Port = 1 }, LoginRights.CanWrite, "", 1);
        await app.Connections.RecheckRightsAsync(DateTime.UtcNow.AddHours(25));
        Assert.Equal(LoginRights.CanWrite, (await app.Connections.CurrentAsync())!.Rights);
    }

    [Fact]
    public void A_built_in_reader_role_counts_as_read_only()
    {
        static LoginRights Of(params string[] reasons) => ConnectionService.RightsOf(new AIDashboards.Db.WriteCheckResult(reasons));
        Assert.Equal(LoginRights.ReadOnly, Of());
        Assert.Equal(LoginRights.ReadOnly, Of("Schema db_datareader: CONTROL"));
        Assert.Equal(LoginRights.CanWrite, Of("Schema db_datareader: CONTROL", "Schema dbo: INSERT"));
        Assert.Equal(LoginRights.CanWrite, Of(AIDashboards.Db.WriteCheckResult.Unchecked));
        Assert.Equal(LoginRights.Administrator, Of(AIDashboards.Db.WriteCheckResult.Administrator));
    }

    [SqlServerFact]
    public async Task Cards_of_somebody_who_left_move_to_another_editor()
    {
        using var app = new App();
        await app.StartAsync();
        var admin = app.Signed;
        var database = (await app.Connections.CurrentAsync())!;
        foreach (var (name, role) in new[] { ("ann", UserRole.Editor), ("bob", UserRole.Editor), ("sam", UserRole.Viewer) })
            Assert.Null(await app.Accounts.AddAsync(admin, name, name, "another-password", role));
        var users = (await app.Accounts.ListAsync()).ToDictionary(u => u.UserName, u => new Me(u.Id, u.UserName, u.Role));
        var (ann, bob, sam) = (users["ann"], users["bob"], users["sam"]);
        await app.Connections.SetAccessAsync(ann.Id, database.Id, true);
        var live = await app.ProposeAsync("Live", owner: ann.Id);
        var waiting = await app.ProposeAsync("Waiting", owner: ann.Id);
        app.Signed = ann;
        await app.Reviews.ConfirmAsync(live);
        await app.Dashboard.SaveSectionAsync("Orders");
        await app.Dashboard.PlaceAsync(live, "Orders", 0);
        await app.Dashboard.ShareAsync(new Dictionary<int, Dictionary<int, bool>> { [live] = new() { [sam.Id] = true } });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Dashboard.TransferAsync([live], bob.Id));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Dashboard.OwnedAsync());

        app.Signed = admin;
        Assert.Equal([(live, "Live", ann.Id), (waiting, "Waiting", ann.Id)], (await app.Dashboard.OwnedAsync()).Select(c => (c.Id, c.Title, c.OwnerId)));
        // A viewer could not manage them, and bob could not see them without the database.
        Assert.NotNull(await app.Dashboard.TransferAsync([live], sam.Id));
        Assert.Contains($"may not use {database.Name}", await app.Dashboard.TransferAsync([live, waiting], bob.Id));
        Assert.All(await app.Dashboard.OwnedAsync(), c => Assert.Equal(ann.Id, c.OwnerId));

        await app.Connections.SetAccessAsync(bob.Id, database.Id, true);
        Assert.Null(await app.Dashboard.TransferAsync([live, waiting], bob.Id));
        app.Signed = bob;
        var moved = Assert.Single(await app.Dashboard.LoadAsync());
        Assert.Equal((true, true, "Orders"), (moved.Mine, moved.CanReview, moved.Section));
        Assert.Equal("Waiting", Assert.Single((await app.Reviews.PendingAsync()).Cards).Definition.Title);
        await app.Reviews.ConfirmAsync(waiting);
        Assert.True(Assert.Single(await app.Dashboard.ShareRowsAsync(), r => r.CardId == live).With[sam.Id]);

        // Ann sees the totals only, and can no longer change it.
        app.Signed = ann;
        var left = Assert.Single(await app.Dashboard.LoadAsync(), c => c.Id == live);
        Assert.Equal((false, false, "bob"), (left.Mine, left.HasRows, left.SharedBy));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Reviews.ReopenAsync(live));
        app.Signed = admin;
        await app.Accounts.ChangeAsync(admin, ann.Id, UserRole.Editor, false);
        Assert.NotNull(await app.Dashboard.TransferAsync([live], ann.Id));
        Assert.Contains((await new AuditService(app, app).ListAsync(AuditKind.Sharing)).Entries, e => e.What == "Moved \"Live\" from ann to bob");
    }

    [SqlServerFact]
    public async Task A_backup_has_no_secrets_and_brings_everything_back_here_or_elsewhere()
    {
        const string secret = "Pa55-of-the-database", key = "sk-key-of-the-owner";
        using var app = new App();
        await app.StartAsync();
        var admin = app.Signed;
        var id = await app.ProposeAsync("Orders waiting");
        await app.Reviews.ConfirmAsync(id);
        await app.Ai.SaveAsync("claude", "", key, true);
        await app.Connections.SaveAsync("postgres", new AIDashboards.Db.ServerSettings("127.0.0.1", "Shop", "reader", secret, true, 1),
            LoginRights.ReadOnly, "", 1);
        string stamp;
        await using (var db = app.CreateDbContext()) stamp = (await db.Users.SingleAsync()).Stamp;

        app.Signed = new Me(1, "editor", UserRole.Editor);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Backups.MakeAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Backups.RestoreAsync(Stream.Null));
        app.Signed = admin;
        var (name, data) = await app.Backups.MakeAsync();
        Assert.EndsWith(".aidbackup", name);
        // Not readable, and not the encrypted form either: every such text starts with these letters.
        var text = System.Text.Encoding.Latin1.GetString(data);
        Assert.Contains("reader", text);
        foreach (var hidden in new[] { secret, key, "CfDJ8" }) Assert.DoesNotContain(hidden, text);

        // Here: what happened since is undone, and the saved password and key still work.
        await app.Dashboard.RemoveAsync(id);
        await app.Accounts.AddAsync(admin, "later", "later", "another-password", UserRole.Admin);
        Assert.Null(await app.Backups.RestoreAsync(new MemoryStream(data)));
        Assert.Equal(15L, (await app.CardAsync(id)).Result!.ItemCount);
        await app.Dashboard.RefreshAsync();
        Assert.Equal(ResultStatus.Ok, (await app.CardAsync(id)).Status);
        Assert.Equal("admin", Assert.Single(await app.Accounts.ListAsync()).UserName);
        Assert.NotNull(await app.Accounts.CheckAsync("admin", "a-test-password"));
        await using (var db = app.CreateDbContext()) Assert.NotEqual(stamp, (await db.Users.SingleAsync()).Stamp);
        var shop = (await app.Connections.ListAsync()).Single(c => c.Name == "Shop").Id;
        Assert.True((await app.Connections.EditAsync(shop)).HasPassword);
        Assert.NotNull(await app.Ai.ProviderAsync());
        Assert.Single(app.Files("app.db.before-restore-*"));
        Assert.Empty(Directory.GetFileSystemEntries(app.Files("backup-work").Single()));

        // On another computer, with other encryption keys: the cards are there, the secrets are asked for.
        using var other = new App();
        await using (var db = other.CreateDbContext()) await AppDatabase.UpgradeAsync(db);
        await other.Accounts.CreateFirstAsync("temporary", "a-test-password");
        Assert.Null(await other.Backups.RestoreAsync(new MemoryStream(data)));
        Assert.Equal(15L, (await other.CardAsync(id)).Result!.ItemCount);
        var edit = await other.Connections.EditAsync(shop);
        Assert.Equal(("127.0.0.1", "reader", false), (edit.Settings!.Server, edit.Settings.User, edit.HasPassword));
        Assert.Null(await other.Ai.ProviderAsync());
        Assert.False((await other.Ai.GetAsync()).HasKey);
        var lost = await other.ProposeAsync("Lost", connection: shop);
        await using (var db = other.CreateDbContext())
        {
            (await db.Cards.SingleAsync(c => c.Id == lost)).State = CardState.Confirmed;
            db.Add(new CardVersion { CardId = lost, DefinitionJson = (await other.CardAsync(id)).Definition.ToJson(), ConfirmedUtc = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        await other.Dashboard.RefreshAsync();
        Assert.Contains("password of this database is not saved here", (await other.CardAsync(lost)).Message);
    }

    [SqlServerFact]
    public async Task A_file_that_is_not_a_good_backup_changes_nothing()
    {
        using var app = new App();
        await app.StartAsync();
        var (_, data) = await app.Backups.MakeAsync();
        async Task<byte[]> ChangedAsync(string sql)
        {
            var file = Path.GetTempFileName();
            await File.WriteAllBytesAsync(file, data);
            await using (var connection = new SqliteConnection($"Data Source={file};Pooling=False"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync();
            }
            var changed = await File.ReadAllBytesAsync(file);
            File.Delete(file);
            return changed;
        }

        var damaged = data.ToArray();
        Array.Fill(damaged, (byte)7, 5000, damaged.Length - 6000);
        foreach (var bad in new[]
                 {
                     [], System.Text.Encoding.ASCII.GetBytes("not a database at all, only some text"), damaged, data[..(data.Length / 2)],
                     await ChangedAsync("PRAGMA application_id = 5"),
                     await ChangedAsync("CREATE TRIGGER t AFTER INSERT ON Users BEGIN DELETE FROM Cards; END"),
                     await ChangedAsync("UPDATE Connections SET ProtectedSettings = 'nonsense'"),
                 })
            Assert.Contains("not a backup", await app.Backups.RestoreAsync(new MemoryStream(bad)));
        Assert.Contains("newer version", await app.Backups.RestoreAsync(new MemoryStream(
            await ChangedAsync("INSERT INTO __EFMigrationsHistory VALUES ('29990101000000_Later', '99')"))));
        Assert.Contains("no administrator", await app.Backups.RestoreAsync(new MemoryStream(await ChangedAsync("UPDATE Users SET Active = 0"))));

        Assert.Empty(app.Files("app.db.before-restore-*"));
        Assert.NotNull(await app.Connections.LatestAnalysisAsync());
        Assert.Empty(Directory.GetFileSystemEntries(app.Files("backup-work").Single()));
    }

    [SqlServerFact]
    public async Task An_approved_card_stays_live_while_it_is_edited()
    {
        using var app = new App();
        await app.StartAsync();
        var id = await app.ProposeAsync("Orders waiting");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Reviews.ReopenAsync(id + 1));
        await app.Reviews.ConfirmAsync(id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.Reviews.ChangeAnswerAsync(id, "q1"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.Reviews.AnswerAsync(id, "q1", ["DONE"], []));

        async Task SeenAsync(string status, long count, bool editing)
        {
            var card = await app.CardAsync(id);
            Assert.Equal((count, editing, CardState.Confirmed), (card.Result!.ItemCount, card.Editing, card.State));
            Assert.Equal([$"the status is \"{status}\""], card.Conditions);
        }

        // Edit is pressed twice, the answer changes, and the data moves on meanwhile.
        await app.Reviews.ReopenAsync(id);
        await app.Reviews.ReopenAsync(id);
        await app.Reviews.ChangeAnswerAsync(id, "q1");
        await app.Reviews.AnswerAsync(id, "q1", ["DONE"], []);
        app.Database.Sql("INSERT INTO Orders VALUES (31, GETDATE(), 'NEW')");
        await app.Dashboard.RefreshAsync();
        await SeenAsync("NEW", 16, true);
        Assert.Single(await app.Dashboard.ShareRowsAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.Dashboard.SetLimitAsync(id, "x", 1));

        // Cancelling leaves nothing of it, also not in the next edit.
        await app.Reviews.CancelEditAsync(id);
        await SeenAsync("NEW", 16, false);
        Assert.Empty((await app.Reviews.PendingAsync()).Cards);
        await app.Reviews.ReopenAsync(id);
        Assert.Equal(["NEW"], Assert.Single((await app.Reviews.PendingAsync()).Cards).Review.Questions[0].Answer!);

        // Approving replaces it.
        await app.Reviews.AnswerAsync(id, "q1", ["DONE"], []);
        await app.Reviews.ConfirmAsync(id);
        await SeenAsync("DONE", 15, false);
        Assert.Empty((await app.Reviews.PendingAsync()).Cards);
    }

    [SqlServerFact]
    public async Task An_upgrade_brings_cards_that_were_being_edited_back()
    {
        using var app = new App();
        await app.StartAsync();
        var id = await app.ProposeAsync("Orders waiting");
        await app.Reviews.ConfirmAsync(id);
        await app.Reviews.ReopenAsync(id);
        var never = await app.ProposeAsync("Never approved");
        await using (var db = app.CreateDbContext())
        {
            await db.GetService<IMigrator>().MigrateAsync("AiLimit");
            // How the last version kept a card that was being edited.
            await db.Database.ExecuteSqlAsync($"UPDATE Cards SET State = 0 WHERE Id = {id}");
            await db.Database.MigrateAsync();
        }
        Assert.True(Assert.Single(await app.Dashboard.LoadAsync()).Editing);
        Assert.Equal([(id, true), (never, false)], (await app.Reviews.PendingAsync()).Cards.Select(c => (c.Id, c.WasLive)));
    }

    [Fact]
    public void The_first_cards_need_no_answers_and_are_three_at_most()
    {
        static ProposedCard Card(int id, string? answer = "x", string? warning = null, bool live = false) => new(id, new CardDefinition(),
            new CardReview(null!, [new Question { Id = "q", Answer = answer is null ? null : [answer] }], [], warning is null ? [] : [warning])) { WasLive = live };

        Assert.Equal([3, 5, 6], ReviewService.Confident(
            [Card(1, answer: null), Card(2, warning: "Slow"), Card(3), Card(4, live: true), Card(5), Card(6), Card(7)]).Select(c => c.Id));
        Assert.Empty(ReviewService.Confident([Card(1, answer: null)]));

        // Two at most about one thing, and the order stays.
        Assert.Equal([1, 2, 5], ReviewService.Confident([.. new[] { "Invoices", "Invoices", "Invoices", "Invoices", "Orders", "Stock" }
            .Select((topic, i) => Card(i + 1) with { Topic = topic })]).Select(c => c.Id));
        Assert.Equal([1, 2], ReviewService.Confident([.. Enumerable.Range(1, 3).Select(i => Card(i) with { Topic = "Invoices" })]).Select(c => c.Id));
    }

    [Fact]
    public void Money_at_risk_comes_first_and_tables_no_longer_used_last()
    {
        static AIDashboards.Ai.Suggestion Card(string title, CardCategory category, string source = "Used") =>
            new(new CardDefinition { Title = title, Category = category, Source = source }, [], [], new AiCard());
        AIDashboards.Db.AnalysedTable Table(string name, int year) => new() { Name = name, Newest = new DateOnly(year, 5, 1) };

        var ordered = ReviewService.Ordered(
            [
                Card("Trend", CardCategory.Insight), Card("Old debts", CardCategory.OverdueMoney, "Dead"), Card("Late", CardCategory.OverdueWork),
                Card("Waiting", CardCategory.WaitingWork, "Unknown"), Card("Debts", CardCategory.OverdueMoney), Card("Debts 2", CardCategory.OverdueMoney),
            ],
            // Contracts end in the future, which does not make the others old.
            [Table("Used", 2026), Table("Dead", 2019), Table("Contracts", 2040)], new DateOnly(2026, 6, 15));
        Assert.Equal(["Debts", "Debts 2", "Late", "Trend", "Waiting", "Old debts"], ordered.Select(c => c.Definition.Title));
    }

    [SqlServerFact]
    public async Task A_waiting_card_knows_what_it_is_about()
    {
        using var app = new App();
        await app.StartAsync();
        await app.ProposeAsync("Orders waiting");
        Assert.Equal("", (await app.Reviews.PendingAsync()).Cards.Single().Topic);
        await app.Connections.SaveProfileAsync(new AIDashboards.Ai.BusinessProfile { Entities = [new("Sales", "", ["Other", "Orders"])] });
        Assert.Equal("Sales", (await app.Reviews.PendingAsync()).Cards.Single().Topic);
    }

    [SqlServerFact]
    public async Task The_history_of_a_card_is_the_last_good_reading_of_each_day_under_its_present_rule()
    {
        using var app = new App();
        await app.StartAsync();
        var id = await app.ProposeAsync("Orders waiting");
        await app.Reviews.ConfirmAsync(id);
        Assert.Empty(await app.Dashboard.HistoryAsync(id));
        Assert.Null((await app.CardAsync(id)).MoreThanLastWeek);

        var noon = DateTime.UtcNow.Date.AddHours(12);
        await using (var db = app.CreateDbContext())
        {
            // The rule was approved 10 days ago; the reading of day 12 belongs to another one.
            (await db.Cards.Include(c => c.Versions).SingleAsync()).Versions.MaxBy(v => v.Id)!.ConfirmedUtc = noon.AddDays(-10).AddHours(-1);
            await db.Connections.ExecuteUpdateAsync(c => c.SetProperty(x => x.TimeZone, "UTC"));
            CardResultRow Row(int daysAgo, int hours, long count, ResultStatus status = ResultStatus.Ok) => new()
            {
                CardId = id, Status = status, RefreshedUtc = noon.AddDays(-daysAgo).AddHours(hours),
                ValuesJson = status == ResultStatus.Ok ? JsonSerializer.Serialize(new CardResult(count, null, [], []), CardDefinition.Json) : null,
            };
            db.AddRange(Row(12, 0, 99), Row(10, 0, 4), Row(8, 0, 5), Row(8, 3, 6), Row(8, 5, 0, ResultStatus.Failed));
            await db.SaveChangesAsync();
        }
        await app.Dashboard.RefreshAsync();

        var line = Assert.Single(await app.Dashboard.HistoryAsync(id));
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        Assert.Equal((today.AddDays(-10), 11, false), (line.Days[0].Day, line.Days.Count, line.IsMoney));
        Assert.Equal([4, 4, 6, 6, 6, 6, 6, 6, 6, 6, 15], line.Days.Select(d => d.Value));
        Assert.Equal($"Up from 4 on {today.AddDays(-10).ToString("d MMM", System.Globalization.CultureInfo.InvariantCulture)} to 15", Display.Moved(line));
        Assert.Equal((11, 6), (Display.DayLabels(line).Length, Display.DayLabels(line).Count(l => l.Length > 0)));
        Assert.Equal("9 more than a week ago", Display.SinceLastWeek(await app.CardAsync(id)));
        // With chosen dates the number is another one, so it is not compared.
        Assert.Null((await app.Dashboard.LoadAsync(new CardDates(today.AddDays(-5), today))).Single().MoreThanLastWeek);

        // Only for people who have the card.
        app.Signed = new Me(99, "stranger", UserRole.Viewer);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Dashboard.HistoryAsync(id));
    }

    [SqlServerFact]
    public async Task An_upgrade_keeps_the_databases_people_could_use()
    {
        using var app = new App();
        await app.StartAsync();
        var database = (await app.Connections.CurrentAsync())!.Id;
        foreach (var (name, role) in new[] { ("editor", UserRole.Editor), ("maker", UserRole.Viewer), ("viewer", UserRole.Viewer) })
            Assert.Null(await app.Accounts.AddAsync(app.Signed, name, name, "another-password", role));
        var users = (await app.Accounts.ListAsync()).ToDictionary(u => u.UserName, u => u.Id);
        await app.ProposeAsync("From when they made cards", owner: users["maker"]);

        await using (var db = app.CreateDbContext())
        {
            await db.GetService<IMigrator>().MigrateAsync("TimedOutResults");
            await db.Database.MigrateAsync();
        }
        Assert.Equal([(users["editor"], database), (users["maker"], database)], (await app.Connections.AccessAsync()).Order());
        // A card shared before could be opened with its records, and still can.
        await using (var db = app.CreateDbContext()) Assert.True((await db.CardPlaces.SingleAsync()).WithRows);
    }

    [SqlServerFact]
    public async Task A_second_database_is_added_beside_the_first_and_removed_alone()
    {
        using var app = new App();
        await app.StartAsync();
        var id = await app.ProposeAsync("Orders waiting");
        await app.Reviews.ConfirmAsync(id);
        using var other = new SqlServerDatabase(withSample: false);
        await app.Connections.SaveAsync("sqlserver", other.Settings(), LoginRights.ReadOnly, "", 1);

        Assert.Equal(2, (await app.Connections.ListAsync()).Count);
        Assert.Null(await app.Connections.LatestAnalysisAsync());
        Assert.NotEmpty(Assert.Single(await app.Dashboard.LoadAsync()).Database);

        await app.Connections.RemoveAsync((await app.Connections.CurrentAsync())!.Id);
        Assert.Equal(15, Assert.Single(await app.Dashboard.LoadAsync()).Result!.ItemCount);
    }

    [Fact]
    public void A_saved_password_only_goes_where_it_was_given_for()
    {
        var saved = new AIDashboards.Db.ServerSettings("db1", "Shop", "reader", "secret", false, 1433);
        var typed = saved with { Password = null };
        string? Used(AIDashboards.Db.ServerSettings settings, AIDashboards.Db.ServerSettings? old) =>
            ConnectionService.WithSavedPassword(settings, old) is { } used ? used.Password ?? "none" : null;

        Assert.Equal("secret", Used(typed with { Server = "DB1", Database = "Other" }, saved));
        Assert.Equal("new", Used(typed with { Server = "db2", Password = "new" }, saved));
        Assert.Equal("none", Used(typed with { User = null }, saved));
        Assert.Null(Used(typed with { Server = "db2" }, saved));
        Assert.Null(Used(typed with { Port = 1434 }, saved));
        Assert.Null(Used(typed with { User = "sa" }, saved));
        Assert.Null(Used(typed with { TrustServerCertificate = true }, saved));
        Assert.Null(Used(typed, null));
        // Checking the certificate from now on is safer, not riskier.
        Assert.Equal("secret", Used(typed, saved with { TrustServerCertificate = true }));
    }

    [SqlServerFact]
    public async Task A_connection_can_be_edited_and_keeps_its_cards()
    {
        using var app = new App();
        await app.StartAsync();
        var card = await app.ProposeAsync("Orders waiting");
        await app.Reviews.ConfirmAsync(card);
        await app.Connections.ShareValuesAsync(true);
        var id = (await app.Connections.CurrentAsync())!.Id;
        const string password = "First-Pass-1!", changed = "Second-Pass-2!";
        var login = $"aidash_edit_{Guid.NewGuid():N}";
        app.Database.Sql($"CREATE LOGIN [{login}] WITH PASSWORD = '{password}'; CREATE USER [{login}] FOR LOGIN [{login}]; GRANT SELECT TO [{login}]");
        try
        {
            var typed = app.Database.Settings(login);
            Assert.Null(await app.Connections.CompleteAsync(id, typed));
            await Assert.ThrowsAsync<InvalidOperationException>(() => app.Connections.UpdateAsync(id, typed, LoginRights.ReadOnly, "", 1));
            await app.Connections.UpdateAsync(id, typed with { Password = password }, LoginRights.ReadOnly, "", 4);

            var edit = await app.Connections.EditAsync(id);
            Assert.Equal((login, null, true, 4), (edit.Settings!.User, edit.Settings.Password, edit.HasPassword, edit.YearStartMonth));
            Assert.Equal(password, (await app.Connections.CompleteAsync(id, typed))!.Password);

            // The case this is for: the password is changed on the server, then in the app.
            SqlServerDatabase.ClearPools();
            app.Database.Sql($"ALTER LOGIN [{login}] WITH PASSWORD = '{changed}'");
            await app.Dashboard.RefreshAsync();
            Assert.Equal(ResultStatus.Failed, (await app.CardAsync(card)).Status);
            await app.Connections.UpdateAsync(id, typed with { Password = changed }, LoginRights.ReadOnly, "", 4);
            await app.Dashboard.RefreshAsync();
            var shown = await app.CardAsync(card);
            Assert.Equal((ResultStatus.Ok, 15L), (shown.Status, shown.Result!.ItemCount));
            Assert.True(await app.Connections.SharesValuesAsync());

            // Another database keeps the card, shows no number for it and asks again before sending names.
            await app.Connections.UpdateAsync(id, app.Database.Settings() with { Database = "tempdb" }, LoginRights.CanWrite, "", 4);
            await app.Dashboard.RefreshAsync();
            Assert.Equal((ResultStatus.NeedsFix, null), ((await app.CardAsync(card)).Status, (await app.CardAsync(card)).Result));
            Assert.Null(await app.Connections.SharesValuesAsync());
            Assert.Equal("tempdb", Assert.Single(await app.Connections.ListAsync()).Name);

            app.Signed = new Me(1, "editor", UserRole.Editor);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Connections.EditAsync(id));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Connections.CompleteAsync(id, typed));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => app.Connections.UpdateAsync(id, typed, LoginRights.ReadOnly, "", 1));
        }
        finally
        {
            SqlServerDatabase.ClearPools();
            app.Database.Sql($"DROP USER [{login}]; DROP LOGIN [{login}]");
        }
    }

    [SqlServerFact]
    public async Task A_saved_profile_and_a_hand_added_link_do_not_stop_suggestions()
    {
        using var app = new App();
        await app.StartAsync();
        await app.ProposeAsync("Orders waiting");
        await app.Connections.SaveProfileAsync(new AIDashboards.Ai.BusinessProfile { SystemType = "Online shop" });
        var structure = await app.Connections.StructureAsync();
        var table = structure.Tables.First(t => t.Key is not null);
        await app.Connections.AddLinkAsync(new AIDashboards.Db.Link(table.Name, table.Key!.Name, table.Name, table.Key.Name, false));

        var screen = await app.Reviews.PrepareAsync(business: "a shop");
        Assert.Contains("Business context (may be empty): a shop", screen.Cards.User);
        Assert.Equal("Online shop", (await app.Connections.ProfileAsync())!.SystemType);
    }

    [SqlServerFact]
    public async Task Picked_values_are_sent_only_while_the_administrator_allows_it()
    {
        using var app = new App();
        await app.StartAsync();
        var id = await app.ProposeAsync("Orders waiting");
        await app.Reviews.AnswerAsync(id, "q1", ["NEW"], []);
        async Task<string> SentAsync() => (await app.Reviews.PrepareAsync()).Cards.User;

        Assert.DoesNotContain("NEW", await SentAsync());
        await app.Connections.ShareValuesAsync(true);
        Assert.Contains("\"values:waiting Orders.Status\":[\"NEW\"]", await SentAsync());
        await app.Connections.ShareValuesAsync(false);
        Assert.DoesNotContain("NEW", await SentAsync());
    }

    [SqlServerFact]
    public async Task Topics_decide_which_tables_are_studied_and_choices_by_hand_are_kept()
    {
        using var app = new App();
        await app.StartAsync();
        app.Database.Sql("""
            CREATE TABLE Customers (Id int PRIMARY KEY, Name varchar(20)); INSERT INTO Customers VALUES (1, 'a');
            CREATE TABLE Machines (Id int PRIMARY KEY, Name varchar(20)); INSERT INTO Machines VALUES (1, 'a');
            CREATE TABLE Staff (Id int PRIMARY KEY, Name varchar(20)); INSERT INTO Staff VALUES (1, 'a');
            CREATE TABLE Rooms (Id int PRIMARY KEY, Name varchar(20)); INSERT INTO Rooms VALUES (1, 'a');
            ALTER TABLE Orders ADD CustomerId int REFERENCES Customers(Id);
            """);
        async Task<string> ChosenAsync() => string.Join(" ",
            (await app.Connections.LatestAnalysisAsync())!.Value.Result.Tables.Where(t => t.Chosen).Select(t => t.Name).Order());
        Task AgainAsync() => app.Connections.StudyAgainAsync(new Progress<AIDashboards.Db.AnalysisProgress>(), default);

        // Without topics the app chooses by score.
        await AgainAsync();
        Assert.Equal("Customers Machines Orders Rooms Staff", await ChosenAsync());

        var profile = new AIDashboards.Ai.BusinessProfile
        {
            Entities = [new("Orders", "", ["Orders"]), new("Machines", "", ["Machines"]) { Use = false }, new("Rooms", "", ["Rooms"]) { ByHand = true }],
        };
        await app.Connections.SaveProfileAsync(profile);
        await app.Connections.StudyTopicsAsync(default);
        Assert.Equal("Customers Orders Rooms", await ChosenAsync());

        // Chosen and refused by hand, both kept by another round and by studying again.
        await app.Connections.SetChosenAsync("Staff", true);
        await app.Connections.SetChosenAsync("Customers", false);
        await AgainAsync();
        Assert.Equal("Orders Rooms Staff", await ChosenAsync());
        profile.Entities[1].Use = true;
        await app.Connections.SaveProfileAsync(profile);
        await app.Connections.StudyTopicsAsync(default);
        Assert.Equal("Machines Orders Rooms Staff", await ChosenAsync());

        // The setup of an earlier version marked every table as decided. That is not a choice by hand.
        await app.Connections.AnalyseAsync(new AIDashboards.Db.TableChoices(new HashSet<string> { "Orders" },
            new HashSet<string> { "Customers", "Machines", "Rooms", "Staff" }), new Progress<AIDashboards.Db.AnalysisProgress>(), default);
        await app.Connections.StudyTopicsAsync(default);
        Assert.Equal("Customers Machines Orders Rooms", await ChosenAsync());
    }

    [SqlServerFact]
    public async Task A_table_that_was_not_used_says_why_and_can_become_a_topic()
    {
        using var app = new App();
        await app.StartAsync();
        app.Database.Sql("""
            CREATE TABLE Machines (Id int PRIMARY KEY, Name varchar(20)); INSERT INTO Machines VALUES (1, 'a');
            CREATE TABLE Parts (Id int PRIMARY KEY, MachineId int REFERENCES Machines(Id)); INSERT INTO Parts VALUES (1, 1);
            CREATE TABLE Regions (Id int PRIMARY KEY, Name varchar(20)); INSERT INTO Regions VALUES (1, 'a');
            CREATE TABLE Staff (Id int PRIMARY KEY, Name varchar(20)); INSERT INTO Staff VALUES (1, 'a');
            CREATE TABLE Refunds (Id int PRIMARY KEY);
            """);
        async Task<string?> WhyAsync(string table)
        {
            var result = (await app.Connections.LatestAnalysisAsync())!.Value.Result;
            return ConnectionService.WhyNotUsed(result.Tables.Single(t => t.Name == table), result, await app.Connections.ProfileAsync());
        }

        // Without topics a table is only added to the others.
        await app.Connections.StudyAgainAsync(new Progress<AIDashboards.Db.AnalysisProgress>(), default);
        await app.Connections.AddTopicAsync("Refunds", "Refunds", default);
        Assert.Null(await app.Connections.ProfileAsync());
        Assert.Null(await WhyAsync("Refunds"));
        Assert.Null(await WhyAsync("Staff"));
        await app.Connections.AnalyseAsync(null, new Progress<AIDashboards.Db.AnalysisProgress>(), default);
        Assert.Equal("Empty", await WhyAsync("Refunds"));

        await app.Connections.SaveProfileAsync(new AIDashboards.Ai.BusinessProfile
        {
            Entities = [new("Orders", "", ["Orders"]), new("Areas", "", ["Regions"]) { Use = false }],
        });
        await app.Connections.StudyTopicsAsync(default);
        Assert.Null(await WhyAsync("Orders"));
        Assert.Equal("Belongs to \"Areas\", which is not ticked", await WhyAsync("Regions"));
        Assert.Equal("Not part of a ticked topic", await WhyAsync("Parts"));
        await app.Connections.SetChosenAsync("Staff", false);
        Assert.Equal("Turned off by hand", await WhyAsync("Staff"));

        // What it points to comes with it, and a topic that was there is ticked, not made twice.
        await app.Connections.AddTopicAsync("Spare parts", "Parts", default);
        Assert.Null(await WhyAsync("Parts"));
        Assert.Null(await WhyAsync("Machines"));
        await app.Connections.AddTopicAsync("Regions", "Regions", default);
        Assert.Null(await WhyAsync("Regions"));
        Assert.Equal(["Orders", "Areas", "Spare parts"], (await app.Connections.ProfileAsync())!.Entities.Where(e => e.Use).Select(e => e.Name));

        app.Signed = new(1, "admin", UserRole.Editor);
        await Assert.ThrowsAnyAsync<Exception>(() => app.Connections.AddTopicAsync("Staff", "Staff", default));
    }

    [SqlServerFact]
    public async Task A_slow_card_holds_up_nothing_else_and_leaves_the_timer_after_three_timeouts()
    {
        using var app = new App();
        await app.StartAsync();
        app.Database.Sql("SELECT * INTO Slow FROM Orders");
        await app.Connections.AnalyseAsync(null, new Progress<AIDashboards.Db.AnalysisProgress>(), default);
        var slow = await app.ProposeAsync("Slow", "Slow");
        await app.Reviews.ConfirmAsync(slow);
        var quick = await app.ProposeAsync("Quick");

        using (var blocker = new Microsoft.Data.SqlClient.SqlConnection(SqlServerDatabase.Admin(app.Database.Name)))
        {
            blocker.Open();
            using var command = blocker.CreateCommand();
            // Readers of this table now wait until their two-second limit.
            command.CommandText = "BEGIN TRAN; UPDATE Slow WITH (TABLOCKX) SET Status = Status";
            command.ExecuteNonQuery();

            // Approving another card does not wait for the refresh that is stuck.
            var full = app.Dashboard.RefreshAsync();
            await app.Reviews.ConfirmAsync(quick);
            Assert.False(full.IsCompleted);
            Assert.Equal(15L, (await app.CardAsync(quick)).Result!.ItemCount);
            await full;
            Assert.Equal((ResultStatus.Failed, 15L), ((await app.CardAsync(slow)).Status, (await app.CardAsync(slow)).Result!.ItemCount));

            await app.Dashboard.RefreshTimedAsync();
            Assert.DoesNotContain("three times", (await app.CardAsync(slow)).Message);
            await app.Dashboard.RefreshTimedAsync();
            Assert.Contains("three times", (await app.CardAsync(slow)).Message);
        }

        async Task<int> ReadsAsync()
        {
            await using var db = app.CreateDbContext();
            return await db.Results.CountAsync(r => r.CardId == slow);
        }
        var before = await ReadsAsync();
        await app.Dashboard.RefreshTimedAsync();
        Assert.Equal(before, await ReadsAsync());
        // By hand it is tried again, and success puts it back on the timer.
        await app.Dashboard.RefreshAsync();
        Assert.Equal(ResultStatus.Ok, (await app.CardAsync(slow)).Status);
        await app.Dashboard.RefreshTimedAsync();
        Assert.Equal(before + 2, await ReadsAsync());
    }

    [SqlServerFact]
    public async Task A_result_for_a_card_changed_meanwhile_is_thrown_away()
    {
        using var app = new App();
        await app.StartAsync();
        var id = await app.ProposeAsync("Orders waiting");
        await app.Reviews.ConfirmAsync(id);

        using var blocker = new Microsoft.Data.SqlClient.SqlConnection(SqlServerDatabase.Admin(app.Database.Name));
        blocker.Open();
        using var command = blocker.CreateCommand();
        command.CommandText = "BEGIN TRAN; UPDATE Orders WITH (TABLOCKX) SET Status = Status";
        command.ExecuteNonQuery();
        var refresh = app.Dashboard.RefreshAsync();
        await Task.Delay(500);
        await using var db = app.CreateDbContext();
        db.Add(new CardVersion { CardId = id, DefinitionJson = (await app.CardAsync(id)).Definition.ToJson(), ConfirmedUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        await refresh;

        Assert.Equal(1, await db.Results.CountAsync());
    }

    [SqlServerFact]
    public async Task A_database_that_cannot_be_reached_fails_once_and_the_others_are_read()
    {
        using var app = new App();
        await app.StartAsync();
        var good = await app.ProposeAsync("Good");
        await app.Reviews.ConfirmAsync(good);
        await app.Connections.SaveAsync("sqlserver", new AIDashboards.Db.ServerSettings("127.0.0.1", "Gone", "a", "b", true, 1), LoginRights.ReadOnly, "", 1);
        int gone, unreadable;
        await using (var db = app.CreateDbContext())
        {
            gone = await db.Connections.Where(c => c.Name == "Gone").Select(c => c.Id).SingleAsync();
            var moved = new Connection { Name = "Moved", DbType = "sqlserver", ProtectedSettings = "from another computer" };
            db.Connections.Add(moved);
            await db.SaveChangesAsync();
            unreadable = moved.Id;
        }
        var lost = new List<int>();
        for (var i = 0; i < 6; i++) lost.Add(await app.ProposeAsync($"Lost {i}", connection: gone));
        var sealed_ = await app.ProposeAsync("Sealed", connection: unreadable);
        await using (var db = app.CreateDbContext())
        {
            // Approved while their databases still answered.
            var rule = (await app.CardAsync(good)).Definition.ToJson();
            foreach (var card in await db.Cards.Include(c => c.Versions).Where(c => c.Id != good).ToListAsync())
            {
                card.State = CardState.Confirmed;
                card.Versions.Add(new CardVersion { DefinitionJson = rule, ConfirmedUtc = DateTime.UtcNow });
            }
            await db.SaveChangesAsync();
        }

        var timer = System.Diagnostics.Stopwatch.StartNew();
        await app.Dashboard.RefreshAsync();
        var took = timer.Elapsed;

        var cards = (await app.Dashboard.LoadAsync()).ToDictionary(c => c.Id);
        Assert.Equal((ResultStatus.Ok, 15L), (cards[good].Status, cards[good].Result!.ItemCount));
        Assert.All(lost, id => Assert.Equal(ResultStatus.Failed, cards[id].Status));
        Assert.Contains("type them again", cards[sealed_].Message);
        // One connection try is at most ten seconds. Six in turn would take far longer.
        Assert.True(took < TimeSpan.FromSeconds(20), $"Took {took}.");
    }

    [SqlServerFact]
    public async Task Approving_or_changing_a_card_reads_only_that_card()
    {
        using var app = new App();
        await app.StartAsync();
        async Task<int> ReadsAsync(int id)
        {
            await using var db = app.CreateDbContext();
            return await db.Results.CountAsync(r => r.CardId == id);
        }
        async Task<DateTime?> OldestAsync()
        {
            await using var db = app.CreateDbContext();
            return await DashboardService.OldestRefreshAsync(db);
        }

        Assert.Null(await OldestAsync());
        var first = await app.ProposeAsync("First");
        await app.Reviews.ConfirmAsync(first);
        var old = DateTime.UtcNow.AddHours(-2);
        await using (var db = app.CreateDbContext())
            await db.Results.ExecuteUpdateAsync(r => r.SetProperty(x => x.RefreshedUtc, old));

        var second = await app.ProposeAsync("Second");
        await using (var db = app.CreateDbContext())
        {
            // A number the owner can change.
            var version = await db.Cards.Where(c => c.Id == second).SelectMany(c => c.Versions).SingleAsync();
            var card = CardDefinition.Parse(version.DefinitionJson);
            version.DefinitionJson = (card with
            {
                Filters = [.. card.Filters, new Filter { Field = "Id", Op = ">", Value = JsonSerializer.SerializeToElement(0) }],
            }).ToJson();
            // Another database that cannot be opened must not matter.
            db.Connections.Add(new Connection { Name = "Broken", DbType = "sqlserver", ProtectedSettings = "not encrypted" });
            await db.SaveChangesAsync();
        }
        app.Database.Sql("UPDATE Orders SET Status = 'DONE' WHERE Id = 2");
        await app.Reviews.ConfirmAsync(second);
        Assert.Equal((1, 1), (await ReadsAsync(first), await ReadsAsync(second)));
        Assert.Equal((15L, 14L), ((await app.CardAsync(first)).Result!.ItemCount, (await app.CardAsync(second)).Result!.ItemCount));

        // The timer still goes by the card that has waited longest.
        Assert.Equal(old, (await OldestAsync())!.Value, TimeSpan.FromSeconds(1));
        Assert.True(RefreshTimer.Due(60, await OldestAsync(), DateTime.UtcNow));

        await app.Dashboard.SetLimitAsync(second, Limits.Of((await app.CardAsync(second)).Definition).Single().Key, 4);
        Assert.Equal((1, 2), (await ReadsAsync(first), await ReadsAsync(second)));
        Assert.Equal(13L, (await app.CardAsync(second)).Result!.ItemCount);

        await app.Dashboard.RefreshAsync();
        Assert.Equal((2, 3), (await ReadsAsync(first), await ReadsAsync(second)));
        Assert.Equal(14L, (await app.CardAsync(first)).Result!.ItemCount);
        Assert.False(RefreshTimer.Due(60, await OldestAsync(), DateTime.UtcNow));
    }

    [SqlServerFact]
    public async Task A_new_status_value_asks_the_owner_again()
    {
        using var app = new App();
        await app.StartAsync();
        var id = await app.ProposeAsync("Orders waiting");
        await app.Reviews.ConfirmAsync(id);
        Assert.Equal((CardState.Confirmed, 15L), ((await app.CardAsync(id)).State, (await app.CardAsync(id)).Result!.ItemCount));

        app.Database.Sql("INSERT INTO Orders VALUES (31, GETDATE(), 'HELD')");
        await app.Dashboard.RefreshAsync();
        var card = await app.CardAsync(id);
        Assert.Equal(CardState.CheckMe, card.State);
        Assert.Contains("HELD", card.Message);

        // It stays marked until the owner has looked.
        await app.Dashboard.RefreshAsync();
        Assert.Equal(CardState.CheckMe, (await app.CardAsync(id)).State);

        await app.Reviews.ReopenAsync(id);
        var (waiting, _) = await app.Reviews.PendingAsync();
        Assert.Equal("q1", ReviewService.Open(Assert.Single(waiting))!.Id);
        // The approved card stays, still marked, until the question is answered and the new version approved.
        Assert.Equal((CardState.CheckMe, 15L), ((await app.CardAsync(id)).State, (await app.CardAsync(id)).Result!.ItemCount));
        await app.Reviews.AnswerAsync(id, "q1", ["NEW", "HELD"], []);
        await app.Reviews.ConfirmAsync(id);
        Assert.Equal((CardState.Confirmed, 16L), ((await app.CardAsync(id)).State, (await app.CardAsync(id)).Result!.ItemCount));
    }

    [SqlServerFact]
    public async Task An_empty_card_says_how_new_its_data_is_and_order_can_be_changed()
    {
        using var app = new App();
        await app.StartAsync();
        var first = await app.ProposeAsync("First");
        var second = await app.ProposeAsync("Second");
        await app.Reviews.ConfirmAsync(first);
        await app.Reviews.ConfirmAsync(second);

        await app.Dashboard.MoveAsync(second, -1);
        Assert.Equal([second, first], (await app.Dashboard.LoadAsync()).Select(c => c.Id));

        app.Database.Sql("UPDATE Orders SET Status = 'DONE'; UPDATE Orders SET OrderDate = DATEADD(day, -100, OrderDate)");
        await app.Dashboard.RefreshAsync();
        var card = await app.CardAsync(first);
        Assert.Equal(0, card.Result!.ItemCount);
        Assert.Equal(DateOnly.FromDateTime(DateTime.Today.AddDays(-101)), card.Result.NewestData);

        await app.Dashboard.RemoveAsync(first);
        Assert.Equal([second], (await app.Dashboard.LoadAsync()).Select(c => c.Id));
    }

    [SqlServerFact]
    public async Task A_broken_card_shows_no_number_and_an_unreachable_database_shows_the_last_one()
    {
        using var app = new App();
        await app.StartAsync();
        var id = await app.ProposeAsync("Orders waiting");
        await app.Reviews.ConfirmAsync(id);

        app.Database.Sql("ALTER DATABASE CURRENT SET OFFLINE WITH ROLLBACK IMMEDIATE");
        SqlServerDatabase.ClearPools();
        await app.Dashboard.RefreshAsync();
        var offline = await app.CardAsync(id);
        Assert.Equal(ResultStatus.Failed, offline.Status);
        Assert.Equal(15, offline.Result!.ItemCount);

        app.Database.Sql($"ALTER DATABASE [{app.Database.Name}] SET ONLINE", database: "master");
        SqlServerDatabase.ClearPools();
        app.Database.Sql("EXEC sp_rename 'Orders.Status', 'State'");
        await app.Dashboard.RefreshAsync();
        var broken = await app.CardAsync(id);
        Assert.Equal(ResultStatus.NeedsFix, broken.Status);
        Assert.Null(broken.Result);
    }
}

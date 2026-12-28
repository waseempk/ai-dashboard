using System.Security.Claims;
using AIDashboards.Data;
using AIDashboards.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace AIDashboards.UnitTests;

public sealed class PasswordResetTests : IDisposable, IDbContextFactory<AppDbContext>
{
    private const string Old = "the-old-password", New = "the-new-password";
    private readonly string _folder = Directory.CreateTempSubdirectory("aid-reset-").FullName;
    private readonly AccountService _accounts;
    private string _said = "";

    [Theory]
    [InlineData("/card/5?period=month&from=2026-01-01", true)]
    [InlineData("/users", true)]
    [InlineData("/", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("users", false)]
    [InlineData("https://evil.example/", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("//evil.example", false)]
    [InlineData("/\\evil.example", false)]
    [InlineData("/\t/evil.example", false)]
    [InlineData("/\n/evil.example", false)]
    [InlineData("/login?ReturnUrl=/login", false)]
    [InlineData("/LOGOUT", false)]
    [InlineData("/_blazor/negotiate", false)]
    [InlineData("/app.css", false)]
    public void After_sign_in_only_a_page_of_this_app_opens(string? asked, bool opens) =>
        Assert.Equal(opens ? asked : "/", AccountService.PageAfterSignIn(asked));

    public PasswordResetTests() => _accounts = new AccountService(this, new LoginThrottle());

    public AppDbContext CreateDbContext() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlite($"Data Source={Path.Combine(_folder, "app.db")};Pooling=False").Options);

    private async Task<AppUser> StartAsync()
    {
        await using var db = CreateDbContext();
        await AppDatabase.UpgradeAsync(db);
        return (await _accounts.CreateFirstAsync("boss", Old))!;
    }

    private async Task<int> RunAsync(string? name, params string[] typed)
    {
        var answers = new Queue<string>(typed);
        var output = new StringWriter();
        string[] args = name is null ? [PasswordReset.Command] : [PasswordReset.Command, name];
        var code = await PasswordReset.RunAsync(args, _folder, _ => answers.TryDequeue(out var next) ? next : null, output);
        _said = output.ToString();
        Assert.DoesNotContain(New, _said);
        return code;
    }

    [Fact]
    public async Task The_only_administrator_gets_a_new_password_and_old_sign_ins_end()
    {
        var user = await StartAsync();
        var signedIn = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()), new Claim("stamp", user.Stamp)]));
        await using var db = CreateDbContext();
        Assert.NotNull(await AccountService.FindAsync(db, signedIn));

        Assert.Equal(0, await RunAsync(null, New, New));

        Assert.Null(await _accounts.CheckAsync("boss", Old));
        Assert.Equal(UserRole.Admin, (await _accounts.CheckAsync("boss", New))!.Role);
        Assert.Null(await AccountService.FindAsync(db, signedIn));
    }

    [Fact]
    public async Task The_audit_log_says_who_and_when_and_holds_no_password()
    {
        var boss = new Me((await StartAsync()).Id, "boss", UserRole.Admin);
        await _accounts.AddAsync(boss, "eve", "Eve", "first-password", UserRole.Editor);
        var eve = (await _accounts.ListAsync()).Single(u => u.UserName == "eve").Id;
        await _accounts.ChangeAsync(boss, eve, UserRole.Viewer, false);
        // Nothing changed, so there is nothing to record.
        await _accounts.ChangeAsync(boss, eve, UserRole.Viewer, false);
        await _accounts.SetPasswordAsync(boss, eve, "second-password");
        await _accounts.CheckAsync("eve", "second-password");
        await _accounts.CheckAsync("my-secret-typed-here", "x");
        await _accounts.CheckAsync("another", "x");
        await _accounts.CheckAsync("boss", Old);
        Assert.Equal(0, await RunAsync(null, New, New));

        await using var db = CreateDbContext();
        var log = await db.Audit.OrderBy(a => a.Id).ToListAsync();
        Assert.Equal(
        [
            "Made the first administrator, boss", "Added eve as Editor", "Changed eve from Editor to Viewer", "Switched eve off",
            "Set the password of eve", "Sign-in failed", "Sign-in failed", "Signed in",
            "Set their own password with the reset-password command",
        ], log.Select(a => a.What));
        Assert.Equal([(eve, 1), (null, 2)], log.Where(a => a.What == "Sign-in failed").Select(a => (a.UserId, a.Times)));
        Assert.DoesNotContain(log, a => (a.Who + a.What).Contains("secret") || a.What.Contains("-password\""));
        Assert.All(log, a => Assert.InRange(a.Utc, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow));

        await Audit.CleanAsync(db, DateTime.UtcNow.AddDays(Audit.DaysKept - 1));
        Assert.Equal(log.Count, await db.Audit.CountAsync());
        await Audit.CleanAsync(db, DateTime.UtcNow.AddDays(Audit.DaysKept + 1));
        Assert.Equal(0, await db.Audit.CountAsync());
    }

    [Fact]
    public async Task A_short_or_mistyped_password_changes_nothing()
    {
        await StartAsync();
        Assert.Equal(1, await RunAsync(null, "short", "short"));
        Assert.Equal(1, await RunAsync(null, New, New + "x"));
        Assert.Equal(1, await RunAsync(null));
        Assert.NotNull(await _accounts.CheckAsync("boss", Old));
    }

    [Fact]
    public async Task With_several_administrators_one_must_be_named_and_others_are_refused()
    {
        var me = await StartAsync();
        var by = new Me(me.Id, "boss", UserRole.Admin);
        await _accounts.AddAsync(by, "second", "Second", Old, UserRole.Admin);
        await _accounts.AddAsync(by, "off", "Off", Old, UserRole.Admin);
        await _accounts.AddAsync(by, "viewer", "Viewer", Old, UserRole.Viewer);
        await _accounts.ChangeAsync(by, (await _accounts.ListAsync()).Single(u => u.UserName == "off").Id, UserRole.Admin, false);

        Assert.Equal(1, await RunAsync(null, New, New));
        Assert.Contains("boss, second", _said);
        Assert.Equal(1, await RunAsync("viewer", New, New));
        Assert.Equal(1, await RunAsync("off", New, New));
        Assert.Equal(0, await RunAsync("SECOND", New, New));

        Assert.NotNull(await _accounts.CheckAsync("second", New));
        Assert.NotNull(await _accounts.CheckAsync("boss", Old));
        Assert.NotNull(await _accounts.CheckAsync("viewer", Old));
    }

    [Fact]
    public async Task A_wrong_folder_or_older_data_is_reported_and_left_alone()
    {
        Assert.Equal(1, await RunAsync(null, New, New));
        Assert.Contains("Run as administrator", _said);
        Assert.Empty(Directory.GetFiles(_folder));

        await File.WriteAllBytesAsync(Path.Combine(_folder, "app.db"), []);
        Assert.Equal(1, await RunAsync(null, New, New));
        Assert.Contains("older version", _said);
    }

    public void Dispose() => Directory.Delete(_folder, true);
}

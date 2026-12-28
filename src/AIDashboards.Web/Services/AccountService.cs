using System.Collections.Concurrent;
using System.Security.Claims;
using AIDashboards.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AIDashboards.Web.Services;

/// <summary>Failed tries slow down the next one for that user name.</summary>
public sealed class LoginThrottle
{
    private sealed class Gate
    {
        public readonly SemaphoreSlim One = new(1, 1);
        public int Failures;
    }

    private const int MostNames = 1000;
    private readonly ConcurrentDictionary<string, Gate> _gates = new(StringComparer.OrdinalIgnoreCase);

    public async Task<bool> TryAsync(string name, Func<Task<bool>> check)
    {
        // Made-up names must not fill the memory: past the limit they share one gate.
        var gate = _gates.GetOrAdd(_gates.Count < MostNames || _gates.ContainsKey(name) ? name : "", _ => new Gate());
        await gate.One.WaitAsync();
        try
        {
            if (gate.Failures > 2) await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(gate.Failures - 2, 5))));
            var ok = await check();
            gate.Failures = ok ? 0 : gate.Failures + 1;
            return ok;
        }
        finally
        {
            gate.One.Release();
        }
    }
}

public sealed record UserInfo(int Id, string UserName, string DisplayName, UserRole Role, bool Active);

public sealed class AccountService(IDbContextFactory<AppDbContext> factory, LoginThrottle throttle)
{
    public const int MinimumLength = 10;
    private const string StampClaim = "stamp";
    private static readonly PasswordHasher<AppUser> Hasher = new();

    public async Task<bool> HasPasswordAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Users.AnyAsync();
    }

    /// <summary>The first account. Only works while there is none.</summary>
    public async Task<AppUser?> CreateFirstAsync(string userName, string password)
    {
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Users.AnyAsync()) return null;
        var user = New(userName, userName, password, UserRole.Admin);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    private static AppUser New(string userName, string displayName, string password, UserRole role)
    {
        var user = new AppUser
        {
            UserName = userName.Trim().ToLowerInvariant(), DisplayName = displayName.Trim(), Role = role,
            Stamp = Guid.NewGuid().ToString("N"),
        };
        user.PasswordHash = Hasher.HashPassword(user, password);
        return user;
    }

    public async Task<AppUser?> CheckAsync(string userName, string password)
    {
        var name = userName.Trim().ToLowerInvariant();
        AppUser? user = null;
        var ok = await throttle.TryAsync(name, async () =>
        {
            await using var db = await factory.CreateDbContextAsync();
            user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.UserName == name && u.Active);
            return user is not null &&
                   Hasher.VerifyHashedPassword(user, user.PasswordHash, password) != PasswordVerificationResult.Failed;
        });
        return ok ? user : null;
    }

    public static Task SignInAsync(HttpContext context, AppUser user) => context.SignInAsync(
        CookieAuthenticationDefaults.AuthenticationScheme,
        new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(ClaimTypes.Name, user.DisplayName.Length > 0 ? user.DisplayName : user.UserName),
            new Claim(ClaimTypes.Role, user.Role.ToString()),
            new Claim(StampClaim, user.Stamp),
        ], CookieAuthenticationDefaults.AuthenticationScheme)));

    /// <summary>The account a sign-in belongs to, or null when it was switched off or changed since.</summary>
    public static async Task<AppUser?> FindAsync(AppDbContext db, ClaimsPrincipal principal)
    {
        if (!int.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id)) return null;
        var stamp = principal.FindFirstValue(StampClaim) ?? "";
        return await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id && u.Active && u.Stamp == stamp);
    }

    public async Task<List<UserInfo>> ListAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Users.AsNoTracking().OrderBy(u => u.UserName)
            .Select(u => new UserInfo(u.Id, u.UserName, u.DisplayName, u.Role, u.Active)).ToListAsync();
    }

    /// <summary>Null when added, otherwise why not.</summary>
    public async Task<string?> AddAsync(Me by, string userName, string displayName, string password, UserRole role)
    {
        Require(by);
        var name = userName.Trim().ToLowerInvariant();
        if (name.Length == 0) return "Give a user name.";
        if (password.Length < MinimumLength) return $"The password needs at least {MinimumLength} characters.";
        await using var db = await factory.CreateDbContextAsync();
        if (await db.Users.AnyAsync(u => u.UserName == name)) return "That user name is taken.";
        db.Users.Add(New(name, displayName, password, role));
        await db.SaveChangesAsync();
        return null;
    }

    public async Task<string?> ChangeAsync(Me by, int userId, UserRole role, bool active)
    {
        Require(by);
        // So there is always someone who can manage the app.
        if (userId == by.Id) return "You cannot change your own role or switch yourself off.";
        await using var db = await factory.CreateDbContextAsync();
        var user = await db.Users.SingleAsync(u => u.Id == userId);
        (user.Role, user.Active, user.Stamp) = (role, active, Guid.NewGuid().ToString("N"));
        await db.SaveChangesAsync();
        return null;
    }

    /// <summary>An administrator sets anyone's password. Others need their old one, checked by the caller.</summary>
    public async Task<string?> SetPasswordAsync(Me by, int userId, string password)
    {
        if (userId != by.Id) Require(by);
        if (password.Length < MinimumLength) return $"The password needs at least {MinimumLength} characters.";
        await using var db = await factory.CreateDbContextAsync();
        var user = await db.Users.SingleAsync(u => u.Id == userId);
        user.PasswordHash = Hasher.HashPassword(user, password);
        user.Stamp = Guid.NewGuid().ToString("N");
        await db.SaveChangesAsync();
        return null;
    }

    public async Task<bool> IsPasswordAsync(int userId, string password)
    {
        await using var db = await factory.CreateDbContextAsync();
        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
        return await throttle.TryAsync(user.UserName, () => Task.FromResult(
            Hasher.VerifyHashedPassword(user, user.PasswordHash, password) != PasswordVerificationResult.Failed));
    }

    private static void Require(Me by)
    {
        if (!by.IsAdmin) throw new UnauthorizedAccessException("Only an administrator can manage users.");
    }
}

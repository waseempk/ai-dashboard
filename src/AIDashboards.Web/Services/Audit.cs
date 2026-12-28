using AIDashboards.Data;
using Microsoft.EntityFrameworkCore;

namespace AIDashboards.Web.Services;

/// <summary>
/// Writes the audit log. Entries say who did what and when, and never hold a password, a key or a value from a
/// connected database.
/// </summary>
public static class Audit
{
    public const int DaysKept = 365;
    private static readonly TimeSpan SameTry = TimeSpan.FromMinutes(10);
    private const string FailedSignIn = "Sign-in failed";

    /// <summary>Adds an entry, to be saved together with the change it is about.</summary>
    public static void Add(AppDbContext db, Me who, AuditKind kind, string what) => db.Audit.Add(new AuditEntry
    {
        Utc = DateTime.UtcNow, UserId = who.Id, Who = who.Name, Kind = kind, What = what,
    });

    /// <summary>
    /// Tries close together are one entry with a count, so guessing cannot fill the disk. A name that does not exist
    /// is not kept: people type their password there by mistake.
    /// </summary>
    public static async Task FailedSignInAsync(AppDbContext db, AppUser? user)
    {
        var since = DateTime.UtcNow - SameTry;
        var id = user?.Id;
        var again = await db.Audit.Where(a => a.Kind == AuditKind.SignIn && a.What == FailedSignIn && a.UserId == id && a.Utc > since)
            .OrderByDescending(a => a.Id).Select(a => a.Id).FirstOrDefaultAsync();
        if (again != 0)
        {
            await db.Audit.Where(a => a.Id == again).ExecuteUpdateAsync(a => a.SetProperty(x => x.Times, x => x.Times + 1));
            return;
        }
        db.Audit.Add(new AuditEntry
        {
            Utc = DateTime.UtcNow, UserId = id, Who = user?.UserName ?? "A name that does not exist", Kind = AuditKind.SignIn, What = FailedSignIn,
        });
        await db.SaveChangesAsync();
    }

    public static Task CleanAsync(AppDbContext db, DateTime nowUtc, CancellationToken cancel = default)
    {
        var cutoff = nowUtc.AddDays(-DaysKept);
        return db.Audit.Where(a => a.Utc < cutoff).ExecuteDeleteAsync(cancel);
    }
}

/// <summary>Reads the audit log. There is no way to change it in the app.</summary>
public sealed class AuditService(IDbContextFactory<AppDbContext> factory, ICurrentUser current)
{
    /// <summary>The latest entries first, at most <paramref name="take"/>, and how many match in all.</summary>
    public async Task<(List<AuditEntry> Entries, int Total)> ListAsync(
        AuditKind? kind = null, int? userId = null, DateOnly? from = null, DateOnly? to = null, int take = 100)
    {
        await current.RequireAsync(UserRole.Admin);
        await using var db = await factory.CreateDbContextAsync();
        // The days are the reader's own; the entries are kept in UTC.
        DateTime? start = from?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime();
        DateTime? end = to?.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime();
        var entries = db.Audit.AsNoTracking().Where(a => (kind == null || a.Kind == kind) && (userId == null || a.UserId == userId) &&
            (start == null || a.Utc >= start) && (end == null || a.Utc < end));
        return (await entries.OrderByDescending(a => a.Id).Take(take).ToListAsync(), await entries.CountAsync());
    }
}

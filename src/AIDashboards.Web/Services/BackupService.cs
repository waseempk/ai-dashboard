using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AIDashboards.Data;
using AIDashboards.Db;
using AIDashboards.Db.Sqlite;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AIDashboards.Web.Services;

/// <summary>
/// One file with everything the app keeps, except database passwords and AI keys. It can be restored on this or another
/// computer. People's own sign-in passwords are in it as hashes, so that they can still sign in.
/// </summary>
public sealed class BackupService(
    IDbContextFactory<AppDbContext> factory, IDataProtectionProvider protection, AppPaths paths, ICurrentUser current)
{
    public const long MaximumBytes = 1L << 30;
    /// <summary>Written into the file, so another SQLite file is not taken for a backup. "AIDB".</summary>
    private const int Marker = 0x41494442;
    private const string NotABackup = "That file is not a backup made by this app, or it is damaged.";
    private static readonly SemaphoreSlim One = new(1, 1);
    private readonly IDataProtector _protector = protection.CreateProtector(ConnectionService.ProtectorPurpose);

    private static AppDbContext Open(string file) => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(
        new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ConnectionString).Options);

    // Inside the data folder, which only the service and administrators of the computer can open.
    private string WorkFolder()
    {
        var folder = Path.Combine(paths.DataDirectory, "backup-work", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    private ServerSettings? Saved(Connection connection)
    {
        try
        {
            return connection.DbType == "sqlite" ? null
                : JsonSerializer.Deserialize<ServerSettings>(_protector.Unprotect(connection.ProtectedSettings));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public async Task<(string Name, byte[] Data)> MakeAsync()
    {
        var me = await current.RequireAsync(UserRole.Admin);
        var folder = WorkFolder();
        try
        {
            var file = Path.Combine(folder, "backup.db");
            await using (var live = await factory.CreateDbContextAsync()) AppDatabase.Copy(live, file);
            await using (var copy = Open(file))
            {
                foreach (var connection in await copy.Connections.ToListAsync())
                    connection.ProtectedSettings = Saved(connection) is { } settings
                        ? JsonSerializer.Serialize(settings with { Password = null }) : "";
                foreach (var setting in await copy.AiSettings.ToListAsync()) setting.ProtectedApiKey = "";
                await copy.SaveChangesAsync();
                await copy.Database.ExecuteSqlRawAsync("PRAGMA journal_mode = DELETE");
                await copy.Database.ExecuteSqlRawAsync(FormattableString.Invariant($"PRAGMA application_id = {Marker}"));
                // Writes the file anew. Without this, what was taken out would still be in its unused pages.
                await copy.Database.ExecuteSqlRawAsync("VACUUM");
            }
            await using (var db = await factory.CreateDbContextAsync())
            {
                Audit.Add(db, me, AuditKind.Databases, "Made a backup");
                await db.SaveChangesAsync();
            }
            return (FormattableString.Invariant($"AI-Dashboards-{DateTime.Now:yyyy-MM-dd-HHmm}.aidbackup"), await File.ReadAllBytesAsync(file));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>
    /// Replaces everything in the app with a backup, after checking it and copying what is there now. Everybody has to
    /// sign in again, with the passwords from the backup.
    /// </summary>
    /// <returns>Null when done, otherwise why not. Then nothing was changed.</returns>
    public async Task<string?> RestoreAsync(Stream upload)
    {
        var me = await current.RequireAsync(UserRole.Admin);
        await One.WaitAsync();
        var folder = WorkFolder();
        try
        {
            var file = Path.Combine(folder, "restore.db");
            await using (var target = File.Create(file)) await upload.CopyToAsync(target);
            try
            {
                if (!await IsBackupAsync(file)) return NotABackup;
                await using var backup = Open(file);
                if ((await backup.Database.GetAppliedMigrationsAsync()).Except(backup.Database.GetMigrations()).Any())
                    return "That backup is from a newer version of the app. Update the app first.";
                await AppDatabase.UpgradeAsync(backup);
                if (!await backup.Users.AnyAsync(u => u.Active && u.Role == UserRole.Admin))
                    return "That backup has no administrator who can sign in, so nobody could manage the app.";
                await PrepareAsync(backup, me);
            }
            catch (Exception error) when (error is SqliteException or DbUpdateException or JsonException or InvalidOperationException)
            {
                return NotABackup;
            }

            await using var live = await factory.CreateDbContextAsync();
            AppDatabase.Backup(live, "before-restore");
            AppDatabase.Replace(live, file);
            return null;
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
            One.Release();
        }
    }

    private static async Task<bool> IsBackupAsync(string file)
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        async Task<string> AskAsync(string sql)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
        }

        return await AskAsync("PRAGMA application_id") == Marker.ToString(CultureInfo.InvariantCulture) &&
               await AskAsync("PRAGMA integrity_check") == "ok" &&
               // The app has none of these. In a file somebody changed they could act later.
               await AskAsync("SELECT COUNT(*) FROM sqlite_master WHERE type IN ('trigger', 'view')") == "0";
    }

    private async Task PrepareAsync(AppDbContext backup, Me me)
    {
        await using var live = await factory.CreateDbContextAsync();
        // On the same computer the passwords need not be typed again, but only for the server and login they were given for.
        var known = (await live.Connections.AsNoTracking().ToListAsync()).Select(Saved).OfType<ServerSettings>().ToList();
        foreach (var connection in await backup.Connections.ToListAsync())
        {
            connection.RightsCheckedUtc = null;
            if (connection.DbType == "sqlite")
            {
                var sample = Path.Combine(paths.DataDirectory, "sample-business.db");
                if (!File.Exists(sample)) SampleData.Create(sample, DashboardService.Today());
                connection.ProtectedSettings = _protector.Protect(sample);
            }
            else if (connection.ProtectedSettings.Length > 0)
            {
                var settings = JsonSerializer.Deserialize<ServerSettings>(connection.ProtectedSettings)! with { Password = null };
                settings = known.Select(k => ConnectionService.WithSavedPassword(settings, k)).FirstOrDefault(s => s?.Password is not null) ?? settings;
                connection.ProtectedSettings = _protector.Protect(JsonSerializer.Serialize(settings));
            }
        }
        var keys = await live.AiSettings.AsNoTracking().ToListAsync();
        foreach (var setting in await backup.AiSettings.ToListAsync())
            setting.ProtectedApiKey = keys.FirstOrDefault(k => k.Provider == setting.Provider)?.ProtectedApiKey ?? "";
        // A sign-in that was ended after the backup must not work again.
        foreach (var user in await backup.Users.ToListAsync()) user.Stamp = Guid.NewGuid().ToString("N");
        // The numbers belong to the people of before, so only the name is kept.
        Audit.Add(backup, me with { Id = 0 }, AuditKind.Databases, "Restored a backup. Entries above this one are from after it");
        await backup.SaveChangesAsync();
    }
}

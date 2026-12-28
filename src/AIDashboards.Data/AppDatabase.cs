using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AIDashboards.Data;

public static class AppDatabase
{
    private const string Baseline = "20261224180029_InitialCreate";

    /// <summary>
    /// Brings the app's own database up to date. Databases made before migrations existed already hold the
    /// baseline tables, so the baseline is recorded as done rather than run.
    /// </summary>
    public static async Task UpgradeAsync(AppDbContext db, CancellationToken cancel = default)
    {
        var history = db.GetService<IHistoryRepository>();
        if (!await history.ExistsAsync(cancel) && await HasTableAsync(db, "Users", cancel))
        {
            await db.Database.ExecuteSqlRawAsync(history.GetCreateIfNotExistsScript(), cancel);
            await db.Database.ExecuteSqlRawAsync(
                history.GetInsertScript(new HistoryRow(Baseline, ProductInfo.GetVersion())), cancel);
        }
        if ((await db.Database.GetPendingMigrationsAsync(cancel)).Any() && await HasTableAsync(db, "Users", cancel))
            Backup(db, "before-upgrade");
        await db.Database.MigrateAsync(cancel);
    }

    private const int BackupsKept = 5;

    private static string FileOf(AppDbContext db) => new SqliteConnectionStringBuilder(db.Database.GetConnectionString()).DataSource;

    private static void Copy(string from, string to)
    {
        using var source = new SqliteConnection($"Data Source={from};Pooling=False");
        using var target = new SqliteConnection($"Data Source={to};Pooling=False");
        source.Open();
        target.Open();
        source.BackupDatabase(target);
    }

    /// <summary>A whole copy, also while the app is in use.</summary>
    public static void Copy(AppDbContext db, string to) => Copy(FileOf(db), to);

    /// <summary>Puts the contents of another file in place of this database, all at once. Open connections see the new contents.</summary>
    public static void Replace(AppDbContext db, string from) => Copy(from, FileOf(db));

    /// <summary>A copy beside the database before it changes as a whole, so that can be undone.</summary>
    public static void Backup(AppDbContext db, string why)
    {
        var file = FileOf(db);
        Copy(file, $"{file}.{why}-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}");

        foreach (var old in Directory.GetFiles(Path.GetDirectoryName(Path.GetFullPath(file))!,
                     $"{Path.GetFileName(file)}.{why}-*").Order().SkipLast(BackupsKept))
            File.Delete(old);
    }

    private static async Task<bool> HasTableAsync(AppDbContext db, string name, CancellationToken cancel) =>
        await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sqlite_master WHERE type = 'table' AND name = {name}")
            .SingleAsync(cancel) > 0;
}

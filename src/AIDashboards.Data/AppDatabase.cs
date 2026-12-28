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
            Backup(db);
        await db.Database.MigrateAsync(cancel);
    }

    private const int BackupsKept = 5;

    /// <summary>A copy beside the database before its shape changes, so a bad upgrade can be undone.</summary>
    private static void Backup(AppDbContext db)
    {
        var file = new SqliteConnectionStringBuilder(db.Database.GetConnectionString()).DataSource;
        var copy = $"{file}.before-upgrade-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}";
        using (var source = new SqliteConnection($"Data Source={file};Pooling=False"))
        using (var target = new SqliteConnection($"Data Source={copy};Pooling=False"))
        {
            source.Open();
            target.Open();
            source.BackupDatabase(target);
        }

        foreach (var old in Directory.GetFiles(Path.GetDirectoryName(Path.GetFullPath(file))!,
                     $"{Path.GetFileName(file)}.before-upgrade-*").Order().SkipLast(BackupsKept))
            File.Delete(old);
    }

    private static async Task<bool> HasTableAsync(AppDbContext db, string name, CancellationToken cancel) =>
        await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sqlite_master WHERE type = 'table' AND name = {name}")
            .SingleAsync(cancel) > 0;
}

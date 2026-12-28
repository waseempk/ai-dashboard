using AIDashboards.Data;
using Microsoft.EntityFrameworkCore;

namespace AIDashboards.Web.Services;

/// <summary>Refreshes the cards as often as the owner asked. Refresh uses no AI.</summary>
public sealed class RefreshTimer(
    IServiceScopeFactory scopes, IDbContextFactory<AppDbContext> factory, ILogger<RefreshTimer> logger) : BackgroundService
{
    public static bool Due(int minutes, DateTime? lastUtc, DateTime nowUtc) =>
        minutes > 0 && (lastUtc is null || nowUtc - lastUtc.Value >= TimeSpan.FromMinutes(minutes));

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        DateTime? attempted = null;
        DateTime cleaned = default, asked = default;
        do
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(stopping);
                if (cleaned != DateTime.UtcNow.Date)
                {
                    await Audit.CleanAsync(db, DateTime.UtcNow, stopping);
                    cleaned = DateTime.UtcNow.Date;
                }
                if (DateTime.UtcNow - asked >= TimeSpan.FromHours(1))
                {
                    asked = DateTime.UtcNow;
                    using var checking = scopes.CreateScope();
                    await checking.ServiceProvider.GetRequiredService<ConnectionService>().RecheckRightsAsync(asked, stopping);
                }
                var minutes = await db.Connections.Select(c => c.RefreshMinutes).FirstOrDefaultAsync(stopping);
                var last = await DashboardService.OldestRefreshAsync(db, stopping);
                // With no cards, or one that cannot be saved, the last attempt counts too.
                if (attempted > last || last is null) last = attempted;
                if (!Due(minutes, last, DateTime.UtcNow)) continue;

                attempted = DateTime.UtcNow;
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<DashboardService>().RefreshTimedAsync(stopping);
                // The wait starts when a long refresh ends, or it would start again at once.
                attempted = DateTime.UtcNow;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // Only the type: database messages can contain values. The next minute tries again.
                logger.LogWarning("Timed refresh failed: {Error}", error.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stopping));
    }
}

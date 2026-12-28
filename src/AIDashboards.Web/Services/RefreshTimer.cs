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
        do
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(stopping);
                var minutes = await db.Connections.Select(c => c.RefreshMinutes).FirstOrDefaultAsync(stopping);
                var last = await db.Results.OrderByDescending(r => r.Id).Select(r => (DateTime?)r.RefreshedUtc)
                    .FirstOrDefaultAsync(stopping);
                // With no cards nothing is saved, so the last attempt counts too.
                if (attempted > last || last is null) last = attempted;
                if (!Due(minutes, last, DateTime.UtcNow)) continue;

                attempted = DateTime.UtcNow;
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<DashboardService>().RefreshAsync(stopping);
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

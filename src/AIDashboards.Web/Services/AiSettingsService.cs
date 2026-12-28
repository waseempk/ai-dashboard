using System.Text.Json;
using AIDashboards.Ai;
using AIDashboards.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AIDashboards.Web.Services;

public sealed record AiSettingsInfo(string Provider, string Model, bool HasKey, bool Fallbacks);

/// <param name="NoReply">Requests with no token count: they failed or were stopped, and may still be charged.</param>
/// <param name="NoPrice">Answered requests to a model that is not in the price list.</param>
public sealed record AiUsage(
    List<AiCall> Latest, int Requests, decimal Cost, int NoReply, int NoPrice, long InputTokens, long OutputTokens);

/// <summary>Each AI service keeps its own key and model. The one saved last is the one used.</summary>
public sealed class AiSettingsService(
    IDbContextFactory<AppDbContext> factory, IDataProtectionProvider protection, ICurrentUser current)
{
    private readonly IDataProtector _protector = protection.CreateProtector("ai-key");

    /// <summary>The settings for one provider, or for the one in use.</summary>
    public async Task<AiSettingsInfo> GetAsync(string? provider = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        var row = provider is null
            ? await db.AiSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Active)
            : await db.AiSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Provider == provider);
        provider = row?.Provider ?? provider ?? AiProviders.Claude;
        return row is null
            ? new(provider, AiProviders.DefaultModel(provider), false, true)
            : new(provider, row.Model, row.ProtectedApiKey.Length > 0, row.Fallbacks);
    }

    /// <summary>An empty key keeps the saved one.</summary>
    public async Task SaveAsync(string provider, string model, string? key, bool fallbacks)
    {
        var me = await current.RequireAsync(UserRole.Admin);
        if (provider != AiProviders.OpenAi) provider = AiProviders.Claude;
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.AiSettings.ToListAsync();
        var row = rows.FirstOrDefault(r => r.Provider == provider);
        if (row is null)
        {
            db.AiSettings.Add(row = new AiSetting { Provider = provider });
            rows.Add(row);
        }
        foreach (var other in rows) other.Active = other == row;
        row.Model = string.IsNullOrWhiteSpace(model) ? AiProviders.DefaultModel(provider) : model.Trim();
        row.Fallbacks = fallbacks;
        if (!string.IsNullOrWhiteSpace(key)) row.ProtectedApiKey = _protector.Protect(key.Trim());
        Audit.Add(db, me, AuditKind.Ai, $"Saved {provider} with model {row.Model}{(string.IsNullOrWhiteSpace(key) ? "" : " and a new key")}");
        await db.SaveChangesAsync();
    }

    public async Task<ITestableAiProvider?> ProviderAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        var row = await db.AiSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Active);
        if (row is null || row.ProtectedApiKey.Length == 0) return null;
        var key = _protector.Unprotect(row.ProtectedApiKey);
        return row.Provider == AiProviders.OpenAi
            ? new OpenAiProvider(new OpenAiSettings(key, row.Model))
            : new ClaudeProvider(new ClaudeSettings(key, row.Model, row.Fallbacks));
    }

    /// <summary>The latest requests between two days, and the estimated cost of all of them.</summary>
    public async Task<AiUsage> UsageAsync(DateOnly? from, DateOnly? to)
    {
        await current.RequireAsync(UserRole.Admin);
        await using var db = await factory.CreateDbContextAsync();
        // The days are the owner's own; the records are kept in UTC.
        var calls = db.AiCalls.AsNoTracking();
        if (from is { } first)
        {
            var start = first.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime();
            calls = calls.Where(c => c.Utc >= start);
        }
        if (to is { } last)
        {
            var end = last.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime();
            calls = calls.Where(c => c.Utc < end);
        }

        var used = await calls.Select(c => new { c.Model, c.InputTokens, c.OutputTokens }).ToListAsync();
        var costs = used.Select(c => Pricing.Cost(c.Model, c.InputTokens, c.OutputTokens)).ToList();
        return new AiUsage(
            await calls.OrderByDescending(c => c.Id).Take(20).ToListAsync(),
            used.Count, costs.Sum() ?? 0,
            used.Count(c => c.InputTokens + c.OutputTokens == 0),
            used.Zip(costs).Count(x => x.First.InputTokens + x.First.OutputTokens > 0 && x.Second is null),
            used.Sum(c => c.InputTokens), used.Sum(c => c.OutputTokens));
    }

    /// <summary>Records every request, and what became of it, around the real provider.</summary>
    public IAiProvider Recorded(IAiProvider inner, int connectionId) => new Recorder(factory, inner, connectionId);

    private sealed class Recorder(IDbContextFactory<AppDbContext> factory, IAiProvider inner, int connectionId) : IAiProvider
    {
        public async Task<AiReply> CompleteAsync(AiRequest request, CancellationToken cancel = default)
        {
            var call = new AiCall
            {
                ConnectionId = connectionId,
                Utc = DateTime.UtcNow,
                Purpose = request.Purpose,
                RequestJson = JsonSerializer.Serialize(new { system = request.System, user = request.User, outputSchema = request.Schema }),
                Outcome = "Cancelled",
            };
            try
            {
                var reply = await inner.CompleteAsync(request, cancel);
                (call.Model, call.InputTokens, call.OutputTokens, call.Outcome) =
                    (reply.Model, reply.InputTokens, reply.OutputTokens, "Answered");
                return reply;
            }
            catch (AiException error)
            {
                call.Outcome = error.Message;
                throw;
            }
            finally
            {
                await using var db = await factory.CreateDbContextAsync(CancellationToken.None);
                db.AiCalls.Add(call);
                await db.SaveChangesAsync(CancellationToken.None);
            }
        }
    }
}

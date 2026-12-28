using System.Net;
using System.Text;
using System.Text.Json;
using AIDashboards.Ai;
using AIDashboards.Data;
using AIDashboards.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace AIDashboards.UnitTests;

public sealed class OpenAiProviderTests
{
    private sealed class FakeServer(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public string Sent { get; private set; } = "";
        public string Url { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Url = request.RequestUri!.ToString();
            Sent = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancel);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static string Reply(string status = "completed", object? content = null) => JsonSerializer.Serialize(new
    {
        id = "resp_1",
        @object = "response",
        created_at = 1_700_000_000,
        status,
        model = "gpt-6.2-sol",
        incomplete_details = status == "incomplete" ? new { reason = "max_output_tokens" } : null,
        output = new[]
        {
            new
            {
                type = "message",
                id = "msg_1",
                status = "completed",
                role = "assistant",
                content = new[] { content ?? new { type = "output_text", text = "{\"tables\":[]}", annotations = Array.Empty<object>() } },
            },
        },
        usage = new
        {
            input_tokens = 1200,
            input_tokens_details = new { cached_tokens = 0 },
            output_tokens = 340,
            output_tokens_details = new { reasoning_tokens = 0 },
            total_tokens = 1540,
        },
    });

    private static readonly AiRequest Request = new("test", "system text", "user text", Prompts.SelectionSchema);

    private static OpenAiProvider Provider(FakeServer server) => new(new OpenAiSettings("test-key-not-real"), new HttpClient(server));

    [Fact]
    public async Task Sends_a_strict_schema_and_asks_for_nothing_to_be_stored()
    {
        var server = new FakeServer(HttpStatusCode.OK, Reply());

        var reply = await Provider(server).CompleteAsync(Request);

        Assert.Equal(("{\"tables\":[]}", "gpt-6.2-sol"), (reply.Json, reply.Model));
        Assert.Equal((1200, 340), (reply.InputTokens, reply.OutputTokens));
        Assert.StartsWith("https://api.openai.com/", server.Url);
        var sent = JsonDocument.Parse(server.Sent).RootElement;
        Assert.False(sent.GetProperty("store").GetBoolean());
        Assert.Equal("system text", sent.GetProperty("instructions").GetString());
        var format = sent.GetProperty("text").GetProperty("format");
        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        Assert.True(format.GetProperty("strict").GetBoolean());
        Assert.False(sent.TryGetProperty("tools", out var tools) && tools.GetArrayLength() > 0);
    }

    [Fact]
    public async Task A_cut_off_or_declined_reply_is_not_used()
    {
        var cut = await Assert.ThrowsAsync<AiException>(
            () => Provider(new FakeServer(HttpStatusCode.OK, Reply("incomplete"))).CompleteAsync(Request));
        var refused = await Assert.ThrowsAsync<AiException>(
            () => Provider(new FakeServer(HttpStatusCode.OK, Reply(content: new { type = "refusal", refusal = "No." }))).CompleteAsync(Request));

        Assert.Equal("The AI reply was cut off.", cut.Message);
        Assert.Equal("The AI declined this request.", refused.Message);
    }

    [Fact]
    public async Task A_bad_key_gives_a_plain_message()
    {
        var server = new FakeServer(HttpStatusCode.Unauthorized,
            """{"error":{"message":"Incorrect API key provided","type":"invalid_request_error","code":"invalid_api_key"}}""");

        var error = await Assert.ThrowsAsync<AiException>(() => Provider(server).CompleteAsync(Request));

        Assert.Contains("API key was not accepted", error.Message);
        Assert.DoesNotContain("test-key-not-real", error.ToString());
    }
}

file sealed class Admin : ICurrentUser
{
    public Task<Me> GetAsync() => Task.FromResult(new Me(1, "admin", AIDashboards.Data.UserRole.Admin));
}

public sealed class AiSettingsTests : IDisposable, IDbContextFactory<AppDbContext>
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"aid-ai-{Guid.NewGuid():N}.db");

    public AppDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={_file};Pooling=False").Options);

    public void Dispose() => File.Delete(_file);

    private sealed class PaidAi(string model, long tokens) : IAiProvider
    {
        public int Asked;
        public TaskCompletionSource Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AiReply> CompleteAsync(AiRequest request, CancellationToken cancel = default)
        {
            Interlocked.Increment(ref Asked);
            await Reply.Task.WaitAsync(cancel);
            return tokens == 0 ? throw new AiException("Failed") : new AiReply("{}", model, tokens, 0);
        }
    }

    [Fact]
    public async Task The_monthly_limit_stops_requests_before_they_are_sent()
    {
        int connection;
        await using (var db = CreateDbContext())
        {
            await AppDatabase.UpgradeAsync(db);
            var added = new Connection { Name = "Shop", DbType = "sqlserver" };
            db.Connections.Add(added);
            await db.SaveChangesAsync();
            connection = added.Id;
            // Last month does not count.
            db.AiCalls.Add(new AiCall { ConnectionId = connection, Utc = DateTime.UtcNow.AddDays(-32), Model = "claude-opus-5-6", InputTokens = 100_000_000 });
            await db.SaveChangesAsync();
        }
        var settings = new AiSettingsService(this, new EphemeralDataProtectionProvider(), new Admin());
        var request = new AiRequest("Test", "", "", new Dictionary<string, System.Text.Json.JsonElement>());
        async Task<PaidAi> AskAsync(string model, long tokens)
        {
            var ai = new PaidAi(model, tokens);
            ai.Reply.SetResult();
            await settings.Recorded(ai, connection).CompleteAsync(request);
            return ai;
        }

        // Without a limit nothing is stopped. One million tokens in cost four dollars.
        await AskAsync("claude-opus-5-6", 1_000_000);
        await settings.SetLimitAsync(8, 2);
        Assert.Equal(new AiLimitInfo(8, 2, 4, 0), await settings.LimitAsync());
        await AskAsync("claude-opus-5-6", 1_000_000);
        var unsent = new PaidAi("claude-opus-5-6", 1);
        var refused = await Assert.ThrowsAsync<AiException>(() => settings.Recorded(unsent, connection).CompleteAsync(request));
        Assert.Equal((0, false), (unsent.Asked, refused.Retry));
        Assert.Equal("This month's AI limit of $8.00 is reached. Nothing was sent. An administrator can raise it under AI settings.", refused.Message);

        // A model without a price, and a failure, are counted by number.
        await settings.SetLimitAsync(100, 2);
        await AskAsync("a-new-model", 5);
        await Assert.ThrowsAsync<AiException>(() => AskAsync("claude-opus-5-6", 0));
        Assert.Contains("2 AI requests of unknown cost", (await Assert.ThrowsAsync<AiException>(() => AskAsync("claude-opus-5-6", 1))).Message);

        // Sent together, with room for two more: only two go out.
        await settings.SetLimitAsync(100, 4);
        var together = new PaidAi("claude-opus-5-6", 10);
        var sent = Enumerable.Range(0, 5).Select(_ => settings.Recorded(together, connection).CompleteAsync(request)).ToList();
        while (sent.Count(t => t.IsFaulted) < 3) await Task.Delay(20).WaitAsync(TimeSpan.FromSeconds(20));
        together.Reply.SetResult();
        await Task.WhenAll(sent).ContinueWith(_ => { });
        Assert.Equal((2, 2), (together.Asked, sent.Count(t => t.IsCompletedSuccessfully)));
        // Their cost is known now, so the places are free again.
        Assert.Equal(2, (await settings.LimitAsync()).Unknown);

        await settings.SetLimitAsync(null, 0);
        await AskAsync("claude-opus-5-6", 1);
        await using var end = CreateDbContext();
        Assert.Empty(await end.AiCalls.Where(c => c.Outcome == "Sent, no reply yet").ToListAsync());
    }

    [Fact]
    public async Task Each_service_keeps_its_own_key_and_the_last_saved_is_used()
    {
        await using (var db = CreateDbContext()) await AppDatabase.UpgradeAsync(db);
        var settings = new AiSettingsService(this, new EphemeralDataProtectionProvider(), new Admin());

        await settings.SaveAsync(AiProviders.Claude, "", "claude-test-key", true);
        Assert.IsType<ClaudeProvider>(await settings.ProviderAsync());

        // Switching without a key must not hand the other service's key over.
        await settings.SaveAsync(AiProviders.OpenAi, "", null, true);
        Assert.Null(await settings.ProviderAsync());

        await settings.SaveAsync(AiProviders.OpenAi, "", "openai-test-key", true);
        Assert.IsType<OpenAiProvider>(await settings.ProviderAsync());
        Assert.Equal(OpenAiSettings.DefaultModel, (await settings.GetAsync()).Model);
        Assert.True((await settings.GetAsync(AiProviders.Claude)).HasKey);

        await using var log = CreateDbContext();
        var said = await log.Audit.Select(a => a.What).ToListAsync();
        Assert.Equal([true, false, true], said.Select(s => s.Contains("new key")));
        Assert.DoesNotContain(said, s => s.Contains("test-key"));
    }
}

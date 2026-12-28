using System.Net;
using System.Text;
using System.Text.Json;
using AIDashboards.Ai;
using AIDashboards.Core;
using AIDashboards.Db;
using AIDashboards.Db.SqlServer;

namespace AIDashboards.UnitTests;

public sealed class CardSuggesterTests
{
    private static readonly QueryContext Context = new(new DateOnly(2026, 6, 15));
    private static readonly Dictionary<(string, string), List<string>> Nothing = [];

    /// <summary>Stands in for the AI: replies with what each test gives it and keeps what it was sent.</summary>
    private sealed class FakeAi(params string[] replies) : IAiProvider
    {
        public List<AiRequest> Sent { get; } = [];

        public Task<AiReply> CompleteAsync(AiRequest request, CancellationToken cancel = default)
        {
            Sent.Add(request);
            return Task.FromResult(new AiReply(replies[Math.Min(Sent.Count, replies.Length) - 1], "fake", 1, 1));
        }
    }

    private sealed class Study : IDisposable
    {
        public SqlServerDatabase Database { get; } = new(withSample: false);
        public SqlServerProvider Provider { get; private set; } = null!;
        public DatabaseStructure Structure { get; private set; } = null!;
        public AnalysisResult Analysis { get; private set; } = null!;
        public SchemaPayload Payload { get; private set; } = null!;

        public static async Task<Study> RunAsync()
        {
            var study = new Study();
            study.Database.Sql(LargeDatabaseTests.Business);
            study.Provider = new SqlServerProvider(study.Database.Settings());
            study.Structure = await study.Provider.ReadStructureAsync();
            study.Analysis = await new SchemaAnalyser(study.Provider).RunAsync();
            study.Payload = new SchemaPayload(study.Structure,
                study.Analysis.Tables.Where(t => t.Chosen).Select(t => t.Name), study.Analysis.Links);
            return study;
        }

        public string Table(string name) => Find(name).GetProperty("id").GetString()!;

        public string Column(string table, string column) => Find(table).GetProperty("columns").EnumerateArray()
            .First(c => c.GetProperty("name").GetString() == column).GetProperty("id").GetString()!;

        private JsonElement Find(string table) => JsonDocument.Parse(Payload.Json).RootElement.GetProperty("tables")
            .EnumerateArray().First(t => t.GetProperty("name").GetString() == $"dbo.{table}");

        public void Dispose() => Database.Dispose();
    }

    private static string Reply(params AiCard[] cards) =>
        JsonSerializer.Serialize(new AiReplyCards { Cards = [.. cards] }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private static AiCard WaitingOrders(Study s, AiFilter? status = null) => new()
    {
        Title = "Orders waiting",
        Definition = new AiDefinition
        {
            Kind = "number",
            Category = "waitingWork",
            Noun = "Orders",
            Source = s.Table("Orders"),
            Lookups = [new AiLookup("cust", s.Table("Customers"), s.Column("Orders", "cust_id"), s.Column("Customers", "Id"))],
            Filters =
            [
                status ?? new AiFilter { Field = s.Column("Orders", "Status"), Op = "in", ValueType = "answer", Values = ["q1"] },
                new AiFilter { Field = s.Column("Orders", "OrderDate"), Op = "<", ValueType = "date", Values = ["today"] },
            ],
            Measures = [new AiMeasure("count", "count", "")],
            AgeFrom = s.Column("Orders", "OrderDate"),
            Detail = [s.Column("Orders", "Id"), $"cust.{s.Column("Customers", "Name")}", s.Column("Orders", "Status")],
        },
        Questions = status is null ? [new AiQuestion("q1", "values", s.Column("Orders", "Status"), "waiting", "Which values mean waiting?")] : [],
    };

    [SqlServerFact]
    public async Task What_is_sent_holds_names_and_links_but_no_data()
    {
        using var s = await Study.RunAsync();
        var request = CardSuggester.CardsRequest(s.Payload);

        Assert.Contains("\"name\":\"dbo.Orders\"", request.User);
        Assert.Contains("\"inferred\":true", request.User);
        foreach (var secret in new[] { "CANCELLED", "Customer 1", "2026-", "rows", s.Database.Name, "localdb" })
            Assert.DoesNotContain(secret, request.User, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Prompts.ProposeCards, request.System);
        // Tables left out of the analysis are not described.
        Assert.DoesNotContain("Invoices_bak", request.User);
    }

    [SqlServerFact]
    public async Task A_card_asks_before_it_counts_and_then_counts_correctly()
    {
        using var s = await Study.RunAsync();
        var suggester = new CardSuggester(s.Provider, new FakeAi(Reply(WaitingOrders(s))));

        var set = await suggester.SuggestAsync(s.Payload, s.Analysis.Links, Context, Nothing);

        var card = Assert.Single(set.Cards);
        Assert.Equal(["values", "link"], card.Questions.Select(q => q.Kind));
        var values = await suggester.ValuesAsync(s.Structure, s.Analysis.Links, "Orders", "Status");
        Assert.Equal(["CANCELLED", "DONE", "NEW"], values.Select(v => v.Value).Order());

        card.Questions[0].Answer = ["NEW"];
        card.Questions[1].Answer = ["yes"];
        var catalog = await s.Provider.ReadCatalogAsync();
        var resolved = CardMapper.Resolve(card.Definition, card.Questions, catalog);
        var result = await new CardRunner(s.Provider).RunAsync(resolved, Context);
        // Every third of 200 orders is NEW, and all are dated before today.
        Assert.Equal(66, result.ItemCount);
        Assert.Contains("status is \"NEW\"", RuleText.Build(resolved));
    }

    [SqlServerFact]
    public async Task A_strong_link_is_used_without_asking_and_named_on_the_card()
    {
        using var s = await Study.RunAsync();
        var sure = s.Analysis.Links.Select(l => l.FromColumn == "cust_id" ? l with { Strong = true } : l).ToList();
        var card = Assert.Single((await new CardSuggester(s.Provider, new FakeAi(Reply(WaitingOrders(s))))
            .SuggestAsync(s.Payload, sure, Context, Nothing)).Cards);
        Assert.Equal(["values"], card.Questions.Select(q => q.Kind));
        Assert.Contains("Orders are matched to customers by \"cust_id\". The app worked this out from your data.", card.Assumptions);

        // One that nobody confirmed is asked about, and one the database declares needs no words.
        var asked = Assert.Single((await new CardSuggester(s.Provider, new FakeAi(Reply(WaitingOrders(s))))
            .SuggestAsync(s.Payload, s.Analysis.Links, Context, Nothing)).Cards);
        Assert.Empty(asked.Assumptions);
        Assert.StartsWith("Does \"cust_id\" in orders say which one of customers it belongs to?", asked.Questions[1].Text);
        var declared = s.Analysis.Links.Select(l => l with { Inferred = false }).ToList();
        Assert.Empty(Assert.Single((await new CardSuggester(s.Provider, new FakeAi(Reply(WaitingOrders(s))))
            .SuggestAsync(s.Payload, declared, Context, Nothing)).Cards).Assumptions);
    }

    [SqlServerFact]
    public async Task Understanding_the_database_keeps_only_real_tables_and_sends_names_only()
    {
        using var s = await Study.RunAsync();
        var ai = new FakeAi("""
            {"systemType":"Online shop","summary":"Sells goods.",
             "entities":[{"name":"Orders","description":"What was bought.","tables":["t1","t99"]},
                         {"name":"Ghosts","description":"Not real.","tables":["t99"]}],
             "goals":[{"title":"Late orders","description":"Orders not yet sent."}]}
            """);
        var profile = await new CardSuggester(s.Provider, ai).UnderstandAsync(s.Structure, s.Analysis.Tables);

        Assert.Equal("Online shop", profile.SystemType);
        var orders = Assert.Single(profile.Entities);
        Assert.Single(orders.Tables);
        Assert.True(Assert.Single(profile.Goals).Use);
        Assert.StartsWith("<database_tables>", ai.Sent[0].User);
    }

    [SqlServerFact]
    public async Task Only_the_first_five_topics_are_ticked_and_a_ticked_one_is_never_hidden()
    {
        using var s = await Study.RunAsync();
        var named = string.Join(",", Enumerable.Range(1, 8).Select(i => $$"""{"name":"Topic {{i}}","description":"","tables":["t1"]}"""));
        // One that names no real table does not take a place.
        var ai = new FakeAi($$"""{"systemType":"Shop","summary":"","entities":[{"name":"Ghosts","description":"","tables":["t99"]},{{named}}],"goals":[]}""");
        var profile = await new CardSuggester(s.Provider, ai).UnderstandAsync(s.Structure, s.Analysis.Tables);

        Assert.Equal(["Topic 1", "Topic 2", "Topic 3", "Topic 4", "Topic 5"], profile.Entities.Where(e => e.Use).Select(e => e.Name));
        var (first, more) = profile.Topics();
        Assert.Equal(5, first.Count);
        Assert.Equal(["Topic 6", "Topic 7", "Topic 8"], more.Select(e => e.Name));

        profile.Entities[0].Use = false;
        profile.Entities[7].Use = true;
        // As it is after it was saved and opened again.
        profile = JsonSerializer.Deserialize<BusinessProfile>(JsonSerializer.Serialize(profile))!;
        (first, more) = profile.Topics();
        Assert.Equal(["Topic 1", "Topic 2", "Topic 3", "Topic 4", "Topic 5", "Topic 8"], first.Select(e => e.Name));
        Assert.Equal(["Topic 6", "Topic 7"], more.Select(e => e.Name));
    }

    [Fact]
    public async Task In_a_large_database_the_ai_sees_every_name_first_and_then_the_columns_of_its_choice()
    {
        // VBAK has the lowest score of a thousand.
        var names = Enumerable.Range(1, 999).Select(i => $"Filler{i}").Append("VBAK").ToList();
        var structure = new DatabaseStructure(names.Select(n => Make.Table(n, 10, Make.Id($"Key_{n}"))).ToList(), []);
        var analysed = names.Select((n, i) => new AnalysedTable { Name = n, Score = 1000 - i, LeftOut = n == "Filler5" ? "Empty" : null }).ToList();
        var ai = new FakeAi("""{"tables":["t999","t70000","t999"]}""",
            """{"systemType":"ERP","summary":"","entities":[{"name":"Orders","description":"","tables":["t61"]}],"goals":[]}""");

        var profile = await new CardSuggester(null!, ai).UnderstandAsync(structure, analysed);

        Assert.Equal(["VBAK"], profile.Entities.Single().Tables);
        Assert.Equal(["Choose tables", "Understand database"], ai.Sent.Select(r => r.Purpose));
        Assert.Contains("\"t999 VBAK\"", ai.Sent[0].User);
        Assert.DoesNotContain("Key_", ai.Sent[0].User);
        Assert.DoesNotContain("Filler5\"", ai.Sent[0].User);
        Assert.Equal(ai.Sent[0].User, CardSuggester.NamesRequest(analysed)!.Value.Request.User);

        // The second holds the best ones and the choice, up to the limit, and nothing that could not be read before.
        static List<string> Sent(AiRequest request) => JsonDocument.Parse(request.User.Split('\n')[1]).RootElement.GetProperty("tables")
            .EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToList();
        var described = Sent(ai.Sent[1]);
        Assert.Equal(CardSuggester.SelectionCandidates, described.Count);
        Assert.Contains("Key_VBAK", ai.Sent[1].User);
        Assert.Contains("Filler60", described);
        Assert.Empty(described.Except(Sent(CardSuggester.UnderstandRequest(structure, analysed).Request)));

        // A small database takes one request.
        Assert.Null(CardSuggester.NamesRequest(analysed.Take(201)));
        ai = new FakeAi("""{"systemType":"ERP","summary":"","entities":[{"name":"Orders","description":"","tables":["t1"]}],"goals":[]}""");
        await new CardSuggester(null!, ai).UnderstandAsync(structure, analysed.Take(201).ToList());
        Assert.Single(ai.Sent);
    }

    /// <summary>Answers nobody until both analysts have asked, so it passes only if they ask at the same time.</summary>
    private sealed class TogetherAi(string reply) : IAiProvider
    {
        private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _asked;

        public async Task<AiReply> CompleteAsync(AiRequest request, CancellationToken cancel = default)
        {
            if (Interlocked.Increment(ref _asked) == 2) _both.SetResult();
            await _both.Task.WaitAsync(TimeSpan.FromSeconds(10), cancel);
            return new AiReply(reply, "fake", 1, 1);
        }
    }

    private sealed class Heard : IProgress<SuggestProgress>
    {
        public List<SuggestProgress> All { get; } = [];
        public void Report(SuggestProgress value) => All.Add(value);
    }

    [SqlServerFact]
    public async Task The_review_sends_only_its_changes_and_the_other_cards_stay()
    {
        using var s = await Study.RunAsync();
        var two = Reply(WaitingOrders(s), WaitingOrders(s) with { Title = "Orders waiting again" });
        var ai = new FakeAi(two, two, """{"fixed":[],"drop":[{"title":"Orders waiting again","reason":"The same card twice."}]}""");

        var set = await new CardSuggester(s.Provider, ai).SuggestTeamAsync(s.Payload, s.Analysis.Links, Context, Nothing);

        Assert.Equal("Orders waiting", Assert.Single(set.Cards).Definition.Title);
        Assert.Equal("The same card twice.", Assert.Single(set.LeftOut).Reason);
        Assert.Equal(3, ai.Sent.Count);
    }

    [Theory]
    [InlineData("gpt-6.2-sol", 12.0)]
    [InlineData("claude-opus-5-6-20261101", 24.0)]
    [InlineData("claude-sonnet-5", 12.0)]
    [InlineData("claude-sonnet-5-5", null)]
    [InlineData("", null)]
    public void The_cost_is_worked_out_only_for_listed_models(string model, double? dollars) =>
        Assert.Equal((decimal?)dollars, Pricing.Cost(model, 1_000_000, 1_000_000));

    [SqlServerFact]
    public async Task The_analysts_work_together_and_each_step_is_reported()
    {
        using var s = await Study.RunAsync();
        var heard = new Heard();

        await new CardSuggester(s.Provider, new TogetherAi(Reply(WaitingOrders(s))))
            .SuggestTeamAsync(s.Payload, s.Analysis.Links, Context, Nothing, progress: heard);

        var done = heard.All.Where(p => p.State == StepState.Done).Select(p => p.Step).Order();
        Assert.Equal([SuggestStep.Attention, SuggestStep.Trends, SuggestStep.Review, SuggestStep.Test], done);
        Assert.Contains(heard.All, p => p is { Step: SuggestStep.Test, Number: 1, Total: 1, Card: "Orders waiting" });
    }

    [SqlServerFact]
    public async Task Two_analysts_propose_and_a_reviewer_has_the_last_word()
    {
        using var s = await Study.RunAsync();
        var ai = new FakeAi(Reply(WaitingOrders(s)));
        var set = await new CardSuggester(s.Provider, ai).SuggestTeamAsync(s.Payload, s.Analysis.Links, Context, Nothing);

        Assert.Equal(["Suggest cards", "Suggest trends", "Review cards"], ai.Sent.Select(r => r.Purpose));
        // The reviewer is given the proposals, and no rows or results.
        Assert.Contains("The analysts proposed:", ai.Sent[2].User);
        Assert.Single(set.Cards);
    }

    [SqlServerFact]
    public async Task Status_names_are_sent_only_when_given_and_the_ais_choice_must_be_one_of_them()
    {
        using var s = await Study.RunAsync();
        var suggester = new CardSuggester(s.Provider, new FakeAi(""));
        var values = await suggester.StatusValuesAsync(s.Structure, s.Analysis.Tables, s.Analysis.Links);
        var payload = new SchemaPayload(s.Structure, s.Analysis.Tables.Where(t => t.Chosen).Select(t => t.Name), s.Analysis.Links, values);

        Assert.Contains("\"value\":\"CANCELLED\"", payload.Json);
        Assert.DoesNotContain("Customer 1", payload.Json);
        Assert.DoesNotContain("CANCELLED", s.Payload.Json);

        AiCard Choosing(params string[] picked) => WaitingOrders(s) with
        {
            Questions = [new AiQuestion("q1", "values", s.Column("Orders", "Status"), "waiting", "Which?", [.. picked])],
        };
        var good = await new CardSuggester(s.Provider, new FakeAi(Reply(Choosing("NEW")))).SuggestAsync(payload, s.Analysis.Links, Context, Nothing);
        var question = good.Cards.Single().Questions[0];
        Assert.True(question.ByAi);
        Assert.Equal(["NEW"], question.Answer);

        var invented = await new CardSuggester(s.Provider, new FakeAi(Reply(Choosing("PENDING")))).SuggestAsync(payload, s.Analysis.Links, Context, Nothing);
        Assert.Null(invented.Cards.Single().Questions[0].Answer);
    }

    [SqlServerFact]
    public async Task A_guessed_code_is_refused_and_the_retry_names_the_problem()
    {
        using var s = await Study.RunAsync();
        var guess = new AiFilter { Field = s.Column("Orders", "Status"), Op = "=", ValueType = "text", Values = ["NEW"] };
        var ai = new FakeAi(Reply(WaitingOrders(s, guess)), Reply(WaitingOrders(s)));

        var set = await new CardSuggester(s.Provider, ai).SuggestAsync(s.Payload, s.Analysis.Links, Context, Nothing);

        Assert.Equal(2, ai.Sent.Count);
        Assert.Contains("must be asked as a question", ai.Sent[1].User);
        Assert.Single(set.Cards);
    }

    [SqlServerFact]
    public async Task Cards_that_cannot_be_checked_are_left_out()
    {
        using var s = await Study.RunAsync();
        var good = WaitingOrders(s);
        var unknown = good with { Title = "Unknown id", Definition = good.Definition with { Source = "t999" } };
        // Shipments.OrderId matched no order, so there is no link to join on.
        var unlinked = good with
        {
            Title = "Made-up join",
            Questions = [],
            Definition = good.Definition with
            {
                Source = s.Table("Shipments"),
                Lookups = [new AiLookup("o", s.Table("Orders"), s.Column("Shipments", "OrderId"), s.Column("Orders", "Id"))],
                Filters = [], AgeFrom = "", Detail = [s.Column("Shipments", "Id")],
            },
        };

        var set = await new CardSuggester(s.Provider, new FakeAi(Reply(unknown, unlinked)))
            .SuggestAsync(s.Payload, s.Analysis.Links, Context, Nothing);

        Assert.Empty(set.Cards);
        Assert.Equal(["Unknown id", "Made-up join"], set.LeftOut.Select(l => l.Title));
    }

    [SqlServerFact]
    public async Task A_card_can_follow_two_links_to_leave_out_test_customers()
    {
        using var database = new SqlServerDatabase(withSample: false);
        database.Sql("""
            CREATE TABLE Customers (Id int PRIMARY KEY, IsTest bit NOT NULL);
            CREATE TABLE Orders (Id int PRIMARY KEY, CustomerId int NOT NULL REFERENCES Customers(Id));
            CREATE TABLE OrderItems (Id int PRIMARY KEY, OrderId int NOT NULL REFERENCES Orders(Id), Quantity int NOT NULL);
            INSERT Customers VALUES (1, 0), (2, 1);
            INSERT Orders VALUES (10, 1), (20, 2);
            INSERT OrderItems VALUES (1, 10, 3), (2, 10, 4), (3, 20, 100);
            """);
        var provider = new SqlServerProvider(database.Settings());
        var structure = await provider.ReadStructureAsync();
        var analysis = await new SchemaAnalyser(provider).RunAsync();
        var payload = new SchemaPayload(structure, structure.Tables.Select(x => x.Name), analysis.Links);
        var tables = JsonDocument.Parse(payload.Json).RootElement.GetProperty("tables").EnumerateArray().ToList();
        JsonElement Table(string name) => tables.First(x => x.GetProperty("name").GetString() == $"dbo.{name}");
        string Id(string table) => Table(table).GetProperty("id").GetString()!;
        string Col(string table, string column) => Table(table).GetProperty("columns").EnumerateArray()
            .First(x => x.GetProperty("name").GetString() == column).GetProperty("id").GetString()!;

        var card = new AiCard
        {
            Title = "Units ordered",
            Definition = new AiDefinition
            {
                Kind = "number", Category = "insight", Noun = "Lines", Source = Id("OrderItems"),
                // Listed the wrong way round on purpose.
                Lookups =
                [
                    new AiLookup("customer", Id("Customers"), $"sale.{Col("Orders", "CustomerId")}", Col("Customers", "Id")),
                    new AiLookup("sale", Id("Orders"), Col("OrderItems", "OrderId"), Col("Orders", "Id")),
                ],
                Filters = [new AiFilter { Field = $"customer.{Col("Customers", "IsTest")}", Op = "=", ValueType = "bool", Values = ["false"] }],
                Measures = [new AiMeasure("units", "sum", Col("OrderItems", "Quantity"))],
                Detail = [Col("OrderItems", "Id")],
            },
        };
        var set = await new CardSuggester(provider, new FakeAi(Reply(card))).SuggestAsync(payload, analysis.Links, Context, Nothing);

        var made = Assert.Single(set.Cards);
        var resolved = CardMapper.Resolve(made.Definition, made.Questions, await provider.ReadCatalogAsync());
        var result = await new CardRunner(provider).RunAsync(resolved, Context);
        Assert.Equal(2, result.ItemCount);
        Assert.Contains("7", JsonSerializer.Serialize(result));
    }

    [SqlServerFact]
    public async Task Remembered_answers_are_used_and_a_refused_link_stays_refused()
    {
        using var s = await Study.RunAsync();
        var suggester = new CardSuggester(s.Provider, new FakeAi(Reply(WaitingOrders(s))));
        var remembered = new Dictionary<(string, string), List<string>> { [("values:waiting", "Orders.Status")] = ["NEW"] };

        var set = await suggester.SuggestAsync(s.Payload, s.Analysis.Links, Context, remembered);
        Assert.Equal(["NEW"], set.Cards.Single().Questions[0].Answer);

        remembered[("link", "Orders.cust_id>Customers.Id")] = ["no"];
        set = await suggester.SuggestAsync(s.Payload, s.Analysis.Links, Context, remembered);
        Assert.Empty(set.Cards);
        Assert.Single(set.LeftOut);
    }

    [SqlServerFact]
    public async Task Remembered_values_are_sent_only_when_the_request_already_holds_them()
    {
        using var s = await Study.RunAsync();
        var remembered = new Dictionary<(string, string), List<string>>
        {
            [("values:waiting", "Orders.Status")] = ["NEW"],
            [("link", "Orders.cust_id>Customers.Id")] = ["yes"],
            [("share", "values")] = ["no"],
        };
        var allowed = new SchemaPayload(s.Structure, s.Analysis.Tables.Where(t => t.Chosen).Select(t => t.Name), s.Analysis.Links,
            new Dictionary<(string, string), List<ValueOption>> { [("Orders", "Status")] = [new("NEW", 1, null)] });

        // Every kind of request, with the answer still used inside the app.
        var previous = WaitingOrders(s) with
        {
            Questions = [new AiQuestion("q1", "values", s.Column("Orders", "Status"), "waiting", "Which?", ["NEW"])],
        };
        var ai = new FakeAi(Reply(WaitingOrders(s)));
        var suggester = new CardSuggester(s.Provider, ai);
        var set = await suggester.SuggestAsync(s.Payload, s.Analysis.Links, Context, remembered, "only new ones", previous);
        await suggester.SuggestTeamAsync(s.Payload, s.Analysis.Links, Context, remembered);
        Assert.Equal(["NEW"], set.Cards.Single().Questions[0].Answer);
        Assert.True(ai.Sent.Count >= 4);
        Assert.All(ai.Sent, r => Assert.DoesNotContain("\"NEW\"", r.User));
        Assert.All(ai.Sent, r => Assert.Contains("values:waiting Orders.Status", r.User));
        Assert.All(ai.Sent, r => Assert.DoesNotContain("share values", r.User));

        Assert.Contains("\"values:waiting Orders.Status\":[\"NEW\"]", CardSuggester.CardsRequest(allowed, remembered).User);
        // A value that was not on the list the owner saw stays private.
        remembered[("values:waiting", "Orders.Status")] = ["NEW", "SECRET"];
        Assert.DoesNotContain("SECRET", CardSuggester.CardsRequest(allowed, remembered).User);
    }
}

public sealed class ClaudeProviderTests
{
    private sealed class FakeServer(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public string Sent { get; private set; } = "";
        public string Headers { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Sent = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancel);
            Headers = request.Headers.ToString();
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, status == HttpStatusCode.OK ? "text/event-stream" : "application/json"),
            };
            response.Headers.Add("x-should-retry", "false");
            return response;
        }
    }

    private static string Stream(string stopReason)
    {
        static string Event(string type, object data) => $"event: {type}\ndata: {JsonSerializer.Serialize(data)}\n\n";
        var usage = new { input_tokens = 1200, output_tokens = 1 };
        return Event("message_start", new
        {
            type = "message_start",
            message = new { id = "msg_1", type = "message", role = "assistant", model = "claude-opus-5-6", content = Array.Empty<object>(), stop_reason = (string?)null, stop_sequence = (string?)null, usage },
        })
        + Event("content_block_start", new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } })
        + Event("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = "{\"tables\":[]}" } })
        + Event("content_block_stop", new { type = "content_block_stop", index = 0 })
        + Event("message_delta", new { type = "message_delta", delta = new { stop_reason = stopReason, stop_sequence = (string?)null }, usage = new { output_tokens = 340 } })
        + Event("message_stop", new { type = "message_stop" });
    }

    private static readonly AiRequest Request = new("test", "system text", "user text", Prompts.SelectionSchema);

    private static ClaudeProvider Provider(FakeServer server, bool fallbacks = true) =>
        new(new ClaudeSettings("test-key-not-real", Fallbacks: fallbacks), new HttpClient(server));

    [Fact]
    public async Task Sends_a_structured_streamed_request_and_reads_the_reply()
    {
        var server = new FakeServer(HttpStatusCode.OK, Stream("end_turn"));

        var reply = await Provider(server).CompleteAsync(Request);

        Assert.Equal("{\"tables\":[]}", reply.Json);
        Assert.Equal((1200, 340), (reply.InputTokens, reply.OutputTokens));
        var sent = JsonDocument.Parse(server.Sent).RootElement;
        Assert.Equal("claude-opus-5-6", sent.GetProperty("model").GetString());
        Assert.True(sent.GetProperty("stream").GetBoolean());
        Assert.Equal("medium", sent.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.Equal("json_schema", sent.GetProperty("output_config").GetProperty("format").GetProperty("type").GetString());
        Assert.Equal("default", sent.GetProperty("fallbacks").GetString());
        Assert.Contains("server-side-fallback-2026-07-01", server.Headers);
        foreach (var absent in new[] { "temperature", "thinking", "tools" }) Assert.False(sent.TryGetProperty(absent, out _));
    }

    [Fact]
    public async Task Fallbacks_can_be_turned_off()
    {
        var server = new FakeServer(HttpStatusCode.OK, Stream("end_turn"));
        await Provider(server, fallbacks: false).CompleteAsync(Request);
        Assert.DoesNotContain("fallbacks", server.Sent);
    }

    [Theory]
    [InlineData("refusal")]
    [InlineData("max_tokens")]
    public async Task An_unfinished_reply_is_not_used(string stop)
    {
        var error = await Assert.ThrowsAsync<AiException>(
            () => Provider(new FakeServer(HttpStatusCode.OK, Stream(stop))).CompleteAsync(Request));
        Assert.True(error.Retry);
    }

    [Fact]
    public async Task A_bad_key_gives_a_plain_message()
    {
        var server = new FakeServer(HttpStatusCode.Unauthorized,
            """{"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key"}}""");
        var error = await Assert.ThrowsAsync<AiException>(() => Provider(server).CompleteAsync(Request));
        Assert.Contains("API key was not accepted", error.Message);
        Assert.DoesNotContain("test-key-not-real", error.ToString());
    }
}

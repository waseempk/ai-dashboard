using System.Text;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Helpers;
using Anthropic.Models.Beta.Messages;

namespace AIDashboards.Ai;

public sealed record ClaudeSettings(string ApiKey, string Model = ClaudeSettings.DefaultModel, bool Fallbacks = true)
{
    public const string DefaultModel = "claude-opus-5-6";

    // The key must not appear if the record is ever written out.
    public override string ToString() => $"ClaudeSettings {{ Model = {Model} }}";
}

public sealed class ClaudeProvider(ClaudeSettings settings, HttpClient? http = null) : ITestableAiProvider
{
    private AnthropicClient Client() => http is null
        ? new AnthropicClient { ApiKey = settings.ApiKey }
        : new AnthropicClient { ApiKey = settings.ApiKey, HttpClient = http };

    /// <summary>Checks the key and model name. It costs nothing and sends no database information.</summary>
    public async Task TestAsync(CancellationToken cancel = default)
    {
        try
        {
            await Client().Models.Retrieve(settings.Model, cancellationToken: cancel);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw Explain(error);
        }
    }

    public async Task<AiReply> CompleteAsync(AiRequest request, CancellationToken cancel = default)
    {
        var parameters = new MessageCreateParams
        {
            Model = settings.Model,
            MaxTokens = 16000,
            System = request.System,
            Messages = [new BetaUserMessageParam { Content = request.User }],
            OutputConfig = new BetaOutputConfig
            {
                Effort = Effort.Medium,
                Format = new BetaJsonOutputFormat { Schema = request.Schema },
            },
        };
        // Lets another Claude model answer if this one declines.
        // Claude Haiku 5.5 has no fallback on the service.
        if (settings.Fallbacks && !settings.Model.Contains("haiku"))
            parameters = parameters with { Betas = ["server-side-fallback-2026-07-01"], Fallbacks = new Default() };

        BetaMessage message;
        try
        {
            var aggregator = new BetaMessageContentAggregator();
            await foreach (var _ in Client().Beta.Messages.CreateStreaming(parameters, cancel).CollectAsync(aggregator)) { }
            message = aggregator.Message();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw Explain(error);
        }

        var stop = message.StopReason?.Raw();
        if (stop != "end_turn")
            throw new AiException(stop switch
            {
                "refusal" => "The AI declined this request.",
                "max_tokens" => "The AI reply was cut off.",
                _ => "The AI reply was not complete.",
            }, retry: true);

        // An earlier text block can hold unfinished JSON, so the last one is read.
        var text = new StringBuilder();
        foreach (var block in message.Content)
            if (block.TryPickText(out var part)) text.Clear().Append(part.Text);
        if (text.Length == 0) throw new AiException("The AI sent an empty reply.", retry: true);

        var usage = message.Usage;
        return new AiReply(text.ToString(), message.Model.Raw(),
            usage.InputTokens + (usage.CacheCreationInputTokens ?? 0) + (usage.CacheReadInputTokens ?? 0),
            usage.OutputTokens);
    }

    // The library has already retried what is worth retrying.
    private static AiException Explain(Exception error) => new(error switch
    {
        AnthropicUnauthorizedException or AnthropicForbiddenException => "The API key was not accepted. Check it under AI settings.",
        AnthropicNotFoundException => "That model name was not found. Check it under AI settings.",
        AnthropicRateLimitException => "The AI service is limiting requests. Wait a minute and try again.",
        Anthropic5xxException => "The AI service is having trouble. Try again shortly.",
        AnthropicBadRequestException e when e.Message.Contains("credit balance", StringComparison.OrdinalIgnoreCase) =>
            "The AI account has no credit left. Check your provider account.",
        AnthropicBadRequestException => "The AI service rejected the request. Check the model name under AI settings.",
        AnthropicIOException or HttpRequestException => "Could not reach the AI service. Check the internet connection.",
        _ => "The AI request failed.",
    }, inner: error);
}

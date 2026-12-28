using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json;
using OpenAI;
using OpenAI.Models;
using OpenAI.Responses;

#pragma warning disable OPENAI001 // The library still marks parts of the Responses API as evolving.

namespace AIDashboards.Ai;

public sealed record OpenAiSettings(string ApiKey, string Model = OpenAiSettings.DefaultModel)
{
    public const string DefaultModel = "gpt-6.2-sol";

    // The key must not appear if the record is ever written out.
    public override string ToString() => $"OpenAiSettings {{ Model = {Model} }}";
}

public sealed class OpenAiProvider(OpenAiSettings settings, HttpClient? http = null) : ITestableAiProvider
{
    private OpenAIClientOptions Options()
    {
        var options = new OpenAIClientOptions();
        if (http is not null) options.Transport = new HttpClientPipelineTransport(http);
        return options;
    }

    private ResponsesClientOptions ResponsesOptions()
    {
        // A long answer can take minutes. The library's 100 seconds cut it off and then sent it again, several
        // times over, each one charged.
        var options = new ResponsesClientOptions { NetworkTimeout = TimeSpan.FromMinutes(5), RetryPolicy = new ClientRetryPolicy(1) };
        if (http is not null) options.Transport = new HttpClientPipelineTransport(http);
        return options;
    }

    public async Task TestAsync(CancellationToken cancel = default)
    {
        try
        {
            await new OpenAIModelClient(new ApiKeyCredential(settings.ApiKey), Options()).GetModelAsync(settings.Model, cancel);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw Explain(error);
        }
    }

    public async Task<AiReply> CompleteAsync(AiRequest request, CancellationToken cancel = default)
    {
        var options = new CreateResponseOptions
        {
            Model = settings.Model,
            Instructions = request.System,
            MaxOutputTokenCount = 16000,
            // Nothing is kept on the service for us to read back later.
            StoredOutputEnabled = false,
            ReasoningOptions = new ResponseReasoningOptions { ReasoningEffortLevel = ResponseReasoningEffortLevel.Medium },
            TextOptions = new ResponseTextOptions
            {
                TextFormat = ResponseTextFormat.CreateJsonSchemaFormat("reply",
                    BinaryData.FromString(JsonSerializer.Serialize(request.Schema)), jsonSchemaIsStrict: true),
            },
        };
        options.InputItems.Add(ResponseItem.CreateUserMessageItem(request.User));

        ResponseResult response;
        try
        {
            var client = new ResponsesClient(new ApiKeyCredential(settings.ApiKey), ResponsesOptions());
            response = await client.CreateResponseAsync(options, cancel);
        }
        catch (Exception error) when (!cancel.IsCancellationRequested)
        {
            throw Explain(error);
        }

        if (response.OutputItems.OfType<MessageResponseItem>().SelectMany(m => m.Content)
            .Any(c => c.Kind == ResponseContentPartKind.Refusal))
            throw new AiException("The AI declined this request.", retry: true);
        if (response.Status != ResponseStatus.Completed)
            throw new AiException(response.IncompleteStatusDetails?.Reason == ResponseIncompleteStatusReason.MaxOutputTokens
                ? "The AI reply was cut off."
                : "The AI reply was not complete.", retry: true);

        var text = response.GetOutputText();
        if (string.IsNullOrEmpty(text)) throw new AiException("The AI sent an empty reply.", retry: true);

        return new AiReply(text, response.Model, response.Usage?.InputTokenCount ?? 0, response.Usage?.OutputTokenCount ?? 0);
    }

    // The library has already retried what is worth retrying.
    private static AiException Explain(Exception error) => new(error switch
    {
        ClientResultException { Status: 401 or 403 } => "The API key was not accepted. Check it under AI settings.",
        ClientResultException { Status: 404 } => "That model name was not found. Check it under AI settings.",
        ClientResultException { Status: 429 } e when e.Message.Contains("insufficient_quota", StringComparison.OrdinalIgnoreCase) =>
            "The AI account has no credit left. Check your provider account.",
        ClientResultException { Status: 429 } => "The AI service is limiting requests. Wait a minute and try again.",
        ClientResultException { Status: >= 500 } => "The AI service is having trouble. Try again shortly.",
        ClientResultException { Status: 400 } => "The AI service rejected the request. Check the model name under AI settings.",
        ClientResultException { Status: 0 } or HttpRequestException or AggregateException =>
            "Could not reach the AI service. Check the internet connection.",
        OperationCanceledException => "The AI took too long to answer.",
        _ => "The AI request failed.",
    }, inner: error);
}

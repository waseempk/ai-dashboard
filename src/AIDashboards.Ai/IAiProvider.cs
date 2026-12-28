using System.Text.Json;

namespace AIDashboards.Ai;

/// <summary><see cref="System"/> is our fixed text. Anything from the customer's database goes in <see cref="User"/>.</summary>
public sealed record AiRequest(string Purpose, string System, string User, IReadOnlyDictionary<string, JsonElement> Schema);

public sealed record AiReply(string Json, string Model, long InputTokens, long OutputTokens);

/// <summary>A failure with a message that is safe to show. <see cref="Retry"/> means sending again may work.</summary>
public sealed class AiException(string message, bool retry = false, Exception? inner = null) : Exception(message, inner)
{
    public bool Retry { get; } = retry;
}

public interface IAiProvider
{
    Task<AiReply> CompleteAsync(AiRequest request, CancellationToken cancel = default);
}

/// <summary>A provider whose key and model can be checked without sending anything about the database.</summary>
public interface ITestableAiProvider : IAiProvider
{
    Task TestAsync(CancellationToken cancel = default);
}

public static class AiProviders
{
    public const string Claude = "claude";
    public const string OpenAi = "openai";

    public static string DefaultModel(string provider) =>
        provider == OpenAi ? OpenAiSettings.DefaultModel : ClaudeSettings.DefaultModel;
}

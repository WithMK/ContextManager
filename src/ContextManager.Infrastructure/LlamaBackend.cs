using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ContextManager.Core;

namespace ContextManager.Infrastructure;

/// <summary>Single loaded llama-server model, exposed under a stable application alias.</summary>
public sealed class LlamaBackend(HttpClient client, LlamaOptions options) : IChatBackend
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        AllowDuplicateProperties = false,
        MaxDepth = 32
    };
    private int _generating;

    public IReadOnlyList<string> Models { get; } = [options.Alias];

    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probe.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var health = await client.GetFromJsonAsync<Health>("health", Json, probe.Token);
            if (health?.Status != "ok")
                return false;

            var models = await client.GetFromJsonAsync<ModelList>("v1/models", Json, probe.Token);
            return models?.Data?.Any(item => item?.Id == options.Model) == true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        {
            return false;
        }
    }

    public async Task<ChatResult> CompleteAsync(ChatRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _generating, 1, 0) != 0)
            throw new BackendException(BackendFailure.Busy);

        try
        {
            // Do not forward client credentials, session IDs or arbitrary request fields.
            var payload = new
            {
                model = options.Model,
                request.Messages,
                request.Temperature,
                request.MaxTokens,
                stream = false
            };
            // Once dispatched, keep the slot until the upstream reply or its own deadline,
            // even when the caller disconnects. No automatic replay of generation requests.
            using var response = await client.PostAsJsonAsync(
                "v1/chat/completions", payload, Json, CancellationToken.None);
            if (!response.IsSuccessStatusCode)
                throw new BackendException(await ClassifyAsync(response));

            var completion = await response.Content.ReadFromJsonAsync<Completion>(Json);
            if (completion?.Choices is not [{ Message: { Role: "assistant", Content: { } text } message,
                    FinishReason: "stop" or "length" } choice]
                || string.IsNullOrWhiteSpace(text) || message.ToolCalls is { Length: > 0 })
                throw new BackendException(BackendFailure.InvalidResponse);

            TokenUsage? usage = null;
            if (completion.Usage is not null)
            {
                if (completion.Usage is not { PromptTokens: >= 0, CompletionTokens: >= 0 } counts)
                    throw new BackendException(BackendFailure.InvalidResponse);
                usage = new TokenUsage(counts.PromptTokens.Value, counts.CompletionTokens.Value);
            }
            return new ChatResult(text, choice.FinishReason, usage);
        }
        catch (JsonException)
        {
            throw new BackendException(BackendFailure.InvalidResponse);
        }
        finally
        {
            Volatile.Write(ref _generating, 0);
        }
    }

    private static async Task<BackendFailure> ClassifyAsync(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            return BackendFailure.Busy;
        if (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout)
            throw new TimeoutException();
        if (response.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity
            or HttpStatusCode.RequestEntityTooLarge))
            return BackendFailure.Unavailable;
        try
        {
            var error = (await response.Content.ReadFromJsonAsync<ErrorBody>(Json))?.Error;
            if (error?.Type is "exceed_context_size_error" or "context_length_exceeded"
                || error?.Code.ToString() == "context_length_exceeded")
                return BackendFailure.ContextExceeded;
        }
        catch (JsonException)
        {
            // The original body may contain private input and must never be echoed.
        }
        return BackendFailure.Rejected;
    }

    private sealed record Health(string? Status);
    private sealed record ModelList(ModelEntry?[]? Data);
    private sealed record ModelEntry(string? Id);
    private sealed record Completion(Choice?[]? Choices, Counts? Usage);
    private sealed record Choice(Message? Message, string? FinishReason);
    private sealed record Message(string? Role, string? Content, JsonElement[]? ToolCalls);
    private sealed record Counts(int? PromptTokens, int? CompletionTokens);
    private sealed record ErrorBody(ErrorDetail? Error);
    private sealed record ErrorDetail(string? Type, JsonElement Code);
}

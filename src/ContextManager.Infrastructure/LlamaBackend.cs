using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ContextManager.Core;

namespace ContextManager.Infrastructure;

/// <summary>Single loaded llama-server model, exposed under a stable application alias.</summary>
public sealed class LlamaBackend(HttpClient client, LlamaOptions options, Func<bool>? managedRunning = null) : IChatBackend
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        AllowDuplicateProperties = false,
        MaxDepth = 32
    };

    public IReadOnlyList<string> Models { get; } = [options.Alias];

    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        if (managedRunning is not null && !managedRunning()) return false;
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

    // Only read aggregate counts. Slot details may contain another session's text.
    public async Task<bool?> IsIdleAsync(CancellationToken cancellationToken)
    {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        probe.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var metrics = await client.GetStringAsync("metrics", probe.Token);
            int? processing = null, deferred = null;
            foreach (var row in metrics.Split('\n'))
            {
                var fields = row.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length == 0 || fields[0] is not
                    ("llamacpp:requests_processing" or "llamacpp:requests_deferred"))
                    continue;
                if (fields.Length != 2 || !int.TryParse(fields[1], out var count) || count < 0)
                    return null;
                if (fields[0] == "llamacpp:requests_processing" && processing is null)
                    processing = count;
                else if (fields[0] == "llamacpp:requests_deferred" && deferred is null)
                    deferred = count;
                else
                    return null;
            }
            return processing is null || deferred is null ? null : processing == 0 && deferred == 0;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return null;
        }
    }

    public async Task<ContextBudget> MeasureAsync(ChatRequest request, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Min(15, options.TimeoutSeconds)));
        var token = deadline.Token;
        try
        {
            // Query the loaded slot, not the model's theoretical training context.
            // Read it again after every restart, even if the public alias is unchanged.
            var props = await client.GetFromJsonAsync<Properties>("props", Json, token);
            if (props is not { TotalSlots: 1, DefaultGenerationSettings.ContextWindow: > 0 })
                throw new BackendException(BackendFailure.ContextUnavailable);
            using var template = await client.PostAsJsonAsync("apply-template",
                new { model = options.Model, request.Messages, add_generation_prompt = true }, Json, token);
            if (template.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
                throw new BackendException(await ClassifyAsync(template));
            template.EnsureSuccessStatusCode();
            var rendered = await template.Content.ReadFromJsonAsync<Rendered>(Json, token);
            if (string.IsNullOrWhiteSpace(rendered?.Prompt))
                throw new BackendException(BackendFailure.ContextUnavailable);

            using var counted = await client.PostAsJsonAsync("tokenize",
                new { content = rendered.Prompt, add_special = true, parse_special = true }, Json, token);
            counted.EnsureSuccessStatusCode();
            var result = await counted.Content.ReadFromJsonAsync<Tokenized>(Json, token);
            if (result?.Tokens is not { Length: > 0 } ids || ids.Any(id => id < 0))
                throw new BackendException(BackendFailure.ContextUnavailable);

            return new ContextBudget(props.DefaultGenerationSettings.ContextWindow, ids.Length,
                request.MaxTokens, options.SafetyMarginTokens);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BackendException(BackendFailure.ContextUnavailable);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        {
            throw new BackendException(BackendFailure.ContextUnavailable);
        }
    }

    public async Task<ChatResult> CompleteAsync(ChatRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            // Do not forward client credentials, session IDs or arbitrary request fields.
            var payload = new
            {
                model = options.Model,
                request.Messages,
                request.Temperature,
                request.MaxTokens,
                // Each streamed write lets llama.cpp notice a closed connection.
                // HttpClient buffers the bounded response before we publish any text.
                stream = true,
                stream_options = new { include_usage = true }
            };
            using var response = await client.PostAsJsonAsync(
                "v1/chat/completions", payload, Json, cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new BackendException(await ClassifyAsync(response));
            if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                return ReadEvents(await response.Content.ReadAsStringAsync(cancellationToken));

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
    }

    private static ChatResult ReadEvents(string body)
    {
        using var lines = new StringReader(body);
        var text = new System.Text.StringBuilder();
        string? finish = null;
        TokenUsage? usage = null;
        while (lines.ReadLine() is { } line)
        {
            if (line.Length == 0 || line.StartsWith(':')) continue;
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                throw new BackendException(BackendFailure.InvalidResponse);
            var data = line.AsSpan(5).Trim();
            if (data.SequenceEqual("[DONE]"))
            {
                if (finish is not ("stop" or "length") || string.IsNullOrWhiteSpace(text.ToString()))
                    throw new BackendException(BackendFailure.InvalidResponse);
                return new ChatResult(text.ToString(), finish, usage);
            }
            var chunk = JsonSerializer.Deserialize<Chunk>(data, Json);
            if (chunk?.Error is { } error)
                throw new BackendException(IsOverflow(error) ? BackendFailure.ContextExceeded : BackendFailure.Unavailable);
            if (chunk?.Choices is null || chunk.Choices.Length > 1)
                throw new BackendException(BackendFailure.InvalidResponse);
            if (chunk.Usage is { } counts)
            {
                if (counts is not { PromptTokens: >= 0, CompletionTokens: >= 0 })
                    throw new BackendException(BackendFailure.InvalidResponse);
                usage = new TokenUsage(counts.PromptTokens.Value, counts.CompletionTokens.Value);
            }
            if (chunk.Choices.Length == 0) continue;
            if (finish != null || chunk.Choices[0] is not { Delta: { } delta } choice ||
                delta.Role is not (null or "assistant") || delta.ToolCalls is { Length: > 0 })
                throw new BackendException(BackendFailure.InvalidResponse);
            text.Append(delta.Content);
            finish = choice.FinishReason;
        }
        throw new BackendException(BackendFailure.InvalidResponse);
    }

    private static bool IsOverflow(ErrorDetail? error) =>
        error?.Type is "exceed_context_size_error" or "context_length_exceeded"
        || error?.Code.ToString() == "context_length_exceeded";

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
            if (IsOverflow(error))
                return BackendFailure.ContextExceeded;
        }
        catch (JsonException)
        {
            // The original body may contain private input and must never be echoed.
        }
        return BackendFailure.Rejected;
    }

    private sealed record Health(string? Status);
    private sealed record Properties(int TotalSlots, GenerationSettings? DefaultGenerationSettings);
    private sealed record GenerationSettings(
        [property: System.Text.Json.Serialization.JsonPropertyName("n_ctx")] int ContextWindow);
    private sealed record Rendered(string? Prompt);
    private sealed record Tokenized(int[]? Tokens);
    private sealed record Chunk(StreamChoice?[]? Choices, Counts? Usage, ErrorDetail? Error);
    private sealed record StreamChoice(Message? Delta, string? FinishReason);
    private sealed record ModelList(ModelEntry?[]? Data);
    private sealed record ModelEntry(string? Id);
    private sealed record Completion(Choice?[]? Choices, Counts? Usage);
    private sealed record Choice(Message? Message, string? FinishReason);
    private sealed record Message(string? Role, string? Content, JsonElement[]? ToolCalls);
    private sealed record Counts(int? PromptTokens, int? CompletionTokens);
    private sealed record ErrorBody(ErrorDetail? Error);
    private sealed record ErrorDetail(string? Type, JsonElement Code);
}

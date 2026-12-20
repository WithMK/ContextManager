namespace ContextManager.Core;

public sealed record ChatMessage(string Role, string Content);

public sealed record ChatRequest(
    string Model,
    IReadOnlyList<ChatMessage> Messages,
    bool Stream = false,
    double Temperature = 0.1,
    int MaxTokens = 1200,
    string? SessionId = null)
{
    public RequestIssue? Validate()
    {
        if (string.IsNullOrWhiteSpace(Model))
            return new("model", "모델 이름이 필요합니다.");
        if (Messages is not { Count: > 0 })
            return new("messages", "메시지가 한 건 이상 필요합니다.");
        for (var i = 0; i < Messages.Count; i++)
        {
            var message = Messages[i];
            if (message is null || message.Role is not ("system" or "user" or "assistant"))
                return new($"messages[{i}].role", "system, user, assistant 역할만 지원합니다.");
            if (string.IsNullOrWhiteSpace(message.Content))
                return new($"messages[{i}].content", "메시지 본문이 필요합니다.");
        }
        if (!double.IsFinite(Temperature) || Temperature is < 0 or > 2)
            return new("temperature", "0에서 2 사이의 값을 사용하세요.");
        if (MaxTokens < 1)
            return new("max_tokens", "최대 출력 토큰 수는 양수여야 합니다.");
        if (SessionId is { Length: > 500 })
            return new("session_id", "세션 ID는 500자 이내여야 합니다.");
        if (Stream)
            return new("stream", "현재 비스트리밍 요청만 지원합니다.", "stream_not_supported");
        return null;
    }
}

public sealed record RequestIssue(string Param, string Message, string Code = "invalid_request");

public sealed record TokenUsage(int PromptTokens, int CompletionTokens)
{
    public long TotalTokens => (long)PromptTokens + CompletionTokens;
}

public sealed record ChatResult(string Content, string FinishReason, TokenUsage? Usage);

/// <summary>Only a configured adapter may advertise models and complete a request.</summary>
public interface IChatBackend
{
    IReadOnlyList<string> Models { get; }
    Task<bool> IsReadyAsync(CancellationToken cancellationToken);
    Task<bool?> IsIdleAsync(CancellationToken cancellationToken);
    Task<ContextBudget> MeasureAsync(ChatRequest request, CancellationToken cancellationToken);
    Task<ChatResult> CompleteAsync(ChatRequest request, CancellationToken cancellationToken);
}

public sealed class UnconfiguredBackend : IChatBackend
{
    public IReadOnlyList<string> Models => Array.Empty<string>();
    public Task<bool> IsReadyAsync(CancellationToken cancellationToken) => Task.FromResult(false);
    public Task<bool?> IsIdleAsync(CancellationToken cancellationToken) => Task.FromResult<bool?>(null);
    public Task<ContextBudget> MeasureAsync(ChatRequest request, CancellationToken cancellationToken)
        => throw new BackendException(BackendFailure.ContextUnavailable);

    public Task<ChatResult> CompleteAsync(ChatRequest request, CancellationToken cancellationToken)
        => throw new InvalidOperationException("No model backend configured.");
}

public enum BackendFailure { InvalidResponse, Rejected, ContextExceeded, ContextUnavailable, Busy, Unavailable, Recovering, Cancelled, UnknownModel }

public sealed class BackendException(BackendFailure failure) : Exception(failure.ToString())
{
    public BackendFailure Failure { get; } = failure;
}

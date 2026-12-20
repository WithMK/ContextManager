using System.Text.Encodings.Web;
using System.Text.Json;

namespace ContextManager.Core;

// History consists only of complete pairs supplied by the caller. Nothing is
// inferred from the wording of messages, and no persistence key is accepted.
public sealed record HistoryTurn(string TurnId, string User, string Assistant, bool CanSummarize = false);
public sealed record ContextSource(string SourceId, string Text);
public sealed record WorkItem(string ItemId, string Text);

public sealed record PlanRequest(
    string Model,
    string Question,
    string? System = null,
    string[]? Constraints = null,
    string[]? Decisions = null,
    ContextSource[]? Sources = null,
    HistoryTurn[]? History = null,
    WorkItem[]? Items = null,
    bool AllowSplit = false,
    int MaxTokens = 1200,
    int SummaryTokens = 384)
{
    public RequestIssue? Validate()
    {
        if (string.IsNullOrWhiteSpace(Model)) return new("model", "모델 이름이 필요합니다.");
        if (string.IsNullOrWhiteSpace(Question)) return new("question", "현재 질문이 필요합니다.");
        if (System is not null && string.IsNullOrWhiteSpace(System)) return new("system", "빈 지시문입니다.");
        if (MaxTokens < 1) return new("max_tokens", "답변 예약량은 양수여야 합니다.");
        if (SummaryTokens < 1) return new("summary_tokens", "요약 예약량은 양수여야 합니다.");
        if (Constraints?.Any(string.IsNullOrWhiteSpace) == true) return new("constraints", "빈 제약 조건입니다.");
        if (Decisions?.Any(string.IsNullOrWhiteSpace) == true) return new("decisions", "빈 결정 사항입니다.");
        if (History is { Length: > 64 }) return new("history", "계획 한 건은 완료된 대화 64쌍까지 지원합니다.");
        if (Items is { Length: > 32 }) return new("items", "계획 한 건은 독립 작업 32개까지 지원합니다.");

        var turns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var turn in History ?? [])
            if (turn is null || !AddId(turns, turn.TurnId) || string.IsNullOrWhiteSpace(turn.User)
                || string.IsNullOrWhiteSpace(turn.Assistant))
                return new("history", "고유한 turn_id와 완료된 질문 및 답변이 필요합니다.");
        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in Sources ?? [])
            if (source is null || !AddId(sources, source.SourceId) || string.IsNullOrWhiteSpace(source.Text))
                return new("sources", "고유한 source_id와 근거 본문이 필요합니다.");
        var items = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Items ?? [])
            if (item is null || !AddId(items, item.ItemId) || string.IsNullOrWhiteSpace(item.Text))
                return new("items", "고유한 item_id와 작업 본문이 필요합니다.");
        return null;
    }

    private static bool AddId(HashSet<string> set, string id) =>
        id is { Length: > 0 and <= 64 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
        && set.Add(id);
}

public sealed record PlanUnit(string[] ItemIds, ContextBudget Budget);
public sealed record ContextPlan(string Action, string Reason, ContextBudget FullBudget,
    string[] SummaryTurnIds, int SummaryReserveTokens, PlanUnit[] Units,
    string? BlockingItemId = null, ContextBudget? BlockingBudget = null);

/// <summary>Advisory measurements only. This component has no generation or storage dependencies.</summary>
public static class ContextPlanner
{
    private static readonly JsonSerializerOptions Payload = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        // This JSON is plain model input, never inserted into HTML.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<ContextPlan> PlanAsync(PlanRequest input,
        Func<ChatRequest, CancellationToken, Task<ContextBudget>> measure, CancellationToken token)
    {
        if (input.Validate() is { } issue) throw new ArgumentException(issue.Message, issue.Param);
        var history = input.History ?? [];
        var items = input.Items ?? [];
        var eligible = history.TakeWhile(t => t.CanSummarize).Count();
        ContextBudget? baseline = null;

        async Task<ContextBudget> Count(int prefix, WorkItem[] batch)
        {
            token.ThrowIfCancellationRequested();
            var messages = new List<ChatMessage>();
            if (input.System is not null) messages.Add(new("system", input.System));
            foreach (var turn in history.Skip(prefix))
            {
                messages.Add(new("user", turn.User));
                messages.Add(new("assistant", turn.Assistant));
            }
            var content = JsonSerializer.Serialize(new
            {
                input.Question, input.Constraints, input.Decisions,
                sources = input.Sources ?? [], items = batch,
                // A real summary will change token boundaries. Always remeasure
                // the complete rendered request after substituting its actual text.
                historical_summary = prefix > 0 ? "" : null
            }, Payload);
            messages.Add(new("user", content));
            var budget = await measure(new ChatRequest(input.Model, messages, MaxTokens: input.MaxTokens), token);
            token.ThrowIfCancellationRequested();
            if (baseline is not null && (baseline.ContextWindow != budget.ContextWindow ||
                baseline.SafetyMarginTokens != budget.SafetyMarginTokens))
                throw new BackendException(BackendFailure.ContextUnavailable);
            return budget;
        }

        var full = await Count(0, items);
        baseline = full;
        var ids = items.Select(i => i.ItemId).ToArray();
        ContextPlan Block(string reason, ContextBudget budget, string? id = null) =>
            new("blocked", reason, full, [], 0, [], id, budget);
        ContextPlan Accept(string action, string reason, int prefix, PlanUnit[] units) =>
            new(action, reason, full, history.Take(prefix).Select(t => t.TurnId).ToArray(),
                prefix == 0 ? 0 : input.SummaryTokens, units);
        bool Fits(ContextBudget budget, int prefix) =>
            budget.Fits && (prefix == 0 || budget.RemainingTokens >= input.SummaryTokens);

        if (full.Fits) return Accept("direct", "fits", 0, [new(ids, full)]);
        if (full.InputLimit == 0) return Block("output_reservation_too_large", full);

        // Prefer one answer. Test complete turns, oldest first, and stop at the
        // first protected turn. Never subtract independently tokenized messages.
        var reduced = full;
        for (var prefix = 1; prefix <= eligible; prefix++)
        {
            reduced = await Count(prefix, items);
            if (Fits(reduced, prefix))
                return Accept("summarize_history", "history_overflow", prefix, [new(ids, reduced)]);
        }
        if (items.Length < 2 || !input.AllowSplit)
        {
            if (items.Length > 1) return Block("split_not_allowed", reduced);
            return Block(reduced.Fits ? "summary_reserve_insufficient" : "protected_input_too_large", reduced);
        }

        // Only explicitly independent items may be separated. First try keeping
        // all history, then the eligible prefix. Never return a partial plan.
        foreach (var prefix in eligible > 0 ? new[] { 0, eligible } : new[] { 0 })
        {
            var units = new List<PlanUnit>();
            foreach (var item in items)
            {
                var part = await Count(prefix, [item]);
                if (!Fits(part, prefix))
                {
                    if (prefix != eligible) break;
                    var shared = await Count(prefix, []);
                    if (!Fits(shared, prefix))
                        return Block(shared.Fits ? "summary_reserve_insufficient" : "protected_input_too_large", shared);
                    return Block("item_too_large", part, item.ItemId);
                }
                units.Add(new([item.ItemId], part));
            }
            if (units.Count == items.Length)
                return Accept(prefix == 0 ? "split_input" : "summarize_and_split",
                    "independent_items", prefix, units.ToArray());
        }
        throw new InvalidOperationException("No terminal planning outcome.");
    }
}

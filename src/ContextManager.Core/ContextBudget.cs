namespace ContextManager.Core;

/// <summary>Counts for the full rendered prompt. No raw text or session identifiers.</summary>
public sealed record ContextBudget(int ContextWindow, int PromptTokens, int ReservedCompletionTokens, int SafetyMarginTokens)
{
    // max_tokens is client-controlled and can be as large as Int32.MaxValue.
    private long Space => (long)ContextWindow - ReservedCompletionTokens - SafetyMarginTokens;
    public long InputLimit => Math.Max(0, Space);
    public long RemainingTokens => Math.Max(0, Space - PromptTokens);
    public long ExcessTokens => Math.Max(0, PromptTokens - Space);
    public bool Fits => ExcessTokens == 0;
}

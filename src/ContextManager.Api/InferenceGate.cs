using System.Security.Cryptography;
using ContextManager.Core;

namespace ContextManager.Api;

internal enum InferenceState { Available, Busy, Recovering, Unavailable }
internal sealed record InferenceOutcome(ContextBudget Budget, ChatResult? Completion);

/// <summary>One per server. Never queue a second request behind model I/O.</summary>
internal sealed class InferenceGate(IChatBackend backend, CancellationToken shutdown)
{
    private readonly object _sync = new();
    private CancellationTokenSource? _current;
    private byte[]? _cancelKey;
    private bool _uncertain = true;
    private long _version;

    public bool Cancel(byte[] key)
    {
        lock (_sync)
        {
            if (_current is null || _cancelKey is null ||
                !CryptographicOperations.FixedTimeEquals(key, _cancelKey))
                return false;
            _cancelKey = null;
            _current.Cancel();
            return true;
        }
    }

    private InferenceState Active => _current!.IsCancellationRequested
        ? InferenceState.Recovering : InferenceState.Busy;

    public async Task<InferenceState> StatusAsync(CancellationToken token)
    {
        long version;
        bool verify;
        lock (_sync)
        {
            if (_current is not null) return Active;
            version = _version;
            verify = _uncertain;
        }
        var state = await ProbeAsync(verify, token);
        lock (_sync)
        {
            if (_current is not null) return Active;
            if (version != _version) return InferenceState.Recovering;
            _uncertain = state != InferenceState.Available;
            return state;
        }
    }

    private async Task<InferenceState> ProbeAsync(bool verify, CancellationToken token)
    {
        if (!await backend.IsReadyAsync(token)) return InferenceState.Unavailable;
        if (await backend.IsIdleAsync(token) != true) return InferenceState.Recovering;
        // Startup and uncertain exits require a second observation. A local HTTP
        // disconnect alone cannot confirm that the previous GPU job has stopped.
        if (verify)
        {
            await Task.Delay(250, token);
            if (await backend.IsIdleAsync(token) != true) return InferenceState.Recovering;
        }
        return InferenceState.Available;
    }

    public async Task<InferenceOutcome> RunAsync(ChatRequest request, byte[]? key, bool preview, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, shutdown);
        bool verify;
        lock (_sync)
        {
            if (_current is not null)
                throw new BackendException(Active == InferenceState.Busy
                    ? BackendFailure.Busy : BackendFailure.Recovering);
            _current = stop;
            _cancelKey = key;
            _version++;
            verify = _uncertain;
        }

        var confirmed = false;
        try
        {
            var state = await ProbeAsync(verify, stop.Token);
            if (state == InferenceState.Unavailable) throw new BackendException(BackendFailure.Unavailable);
            if (state != InferenceState.Available) throw new BackendException(BackendFailure.Recovering);
            if (!backend.Models.Contains(request.Model, StringComparer.Ordinal))
                throw new BackendException(BackendFailure.UnknownModel);
            // Keep measurement and generation inside one admission. A preview never
            // reserves capacity for later, so a real request always remeasures.
            var budget = await backend.MeasureAsync(request, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            var result = preview || !budget.Fits ? null : await backend.CompleteAsync(request, stop.Token);
            lock (_sync)
            {
                stop.Token.ThrowIfCancellationRequested();
                _cancelKey = null;
                confirmed = true;
            }
            return new InferenceOutcome(budget, result);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new BackendException(BackendFailure.Cancelled);
        }
        finally
        {
            lock (_sync)
            {
                _uncertain = !confirmed;
                _version++;
                _cancelKey = null;
                _current = null;
            }
        }
    }
}

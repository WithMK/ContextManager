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

    public Task<InferenceOutcome> RunAsync(ChatRequest request, byte[]? key, bool preview, CancellationToken token)
        => ExecuteAsync(request.Model, key, token, async ct =>
        {
            var budget = await backend.MeasureAsync(request, ct);
            ct.ThrowIfCancellationRequested();
            var result = preview || !budget.Fits ? null : await backend.CompleteAsync(request, ct);
            return new InferenceOutcome(budget, result);
        });

    public Task<ContextPlan> PlanAsync(PlanRequest request, byte[]? key, CancellationToken token)
        => ExecuteAsync(request.Model, key, token, async ct =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            return await ContextPlanner.PlanAsync(request, backend.MeasureAsync, deadline.Token);
        });

    // One lease spans every measurement and any generation. A preview never
    // reserves capacity for a later request.
    private async Task<T> ExecuteAsync<T>(string model, byte[]? key, CancellationToken token,
        Func<CancellationToken, Task<T>> operation)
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
            if (!backend.Models.Contains(model, StringComparer.Ordinal))
                throw new BackendException(BackendFailure.UnknownModel);
            var result = await operation(stop.Token);
            lock (_sync)
            {
                stop.Token.ThrowIfCancellationRequested();
                _cancelKey = null;
                confirmed = true;
            }
            return result;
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

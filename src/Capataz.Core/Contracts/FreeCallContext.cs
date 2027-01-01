namespace Capataz.Core.Contracts;

/// <summary>Why a free route is out for this job, and when it can be called again (null when unknown).</summary>
internal sealed record FreeLimit(string Detail, DateTimeOffset? RetryAt);

/// <summary>What the workers see of the job's free call accounting; <c>FreeCallScope</c>, in Budget, implements it.</summary>
internal abstract class FreeCallContext
{
    private static readonly AsyncLocal<FreeCallContext?> Local = new();
    internal static FreeCallContext? Current => Local.Value;

    /// <summary>The call was not sent. With a <see cref="Limit"/> only that route is out: the caller tries another one.</summary>
    internal sealed class Refused(CancellationToken token, FreeLimit? limit = null) : OperationCanceledException(token)
    {
        /// <summary>Null when the whole job is paused.</summary>
        internal FreeLimit? Limit { get; } = limit;
    }

    internal abstract bool Enforcing { get; }
    internal abstract bool Paused { get; }
    internal abstract CancellationToken Token { get; }
    internal abstract void Stop(string reason, DateTimeOffset? resumeAt = null);

    /// <summary>
    /// The caller has no free model left. True when whoever started it gives the work to another free route; otherwise the job
    /// is now paused. Callers go through <see cref="FreeLimits.Settle"/>.
    /// </summary>
    internal abstract bool NoRouteLeft(FreeLimit limit);
    internal abstract void MarkPartial();
    internal abstract void LocalRefusal();

    internal IDisposable Enter()
    {
        var previous = Local.Value;
        Local.Value = this;
        return new Restore(previous);
    }

    private sealed class Restore(FreeCallContext? previous) : IDisposable
    {
        public void Dispose() => Local.Value = previous;
    }

    /// <summary>
    /// Sends directly without a context or for a paid call; otherwise the context reserves the call first. Neither the cap of the
    /// job (<see cref="Refused"/>) nor a 429 pauses the job here: the caller records the 429, keeps both in a
    /// <see cref="FreeLimits"/>, tries its other free models and settles when none is left.
    /// </summary>
    internal static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request,
        HttpCompletionOption completion, CancellationToken token, string provider, string model, IFreeQuotaTracker? quota,
        bool free = true, Action? onSend = null)
    {
        var context = Current;
        if (context is null || !free)
        {
            onSend?.Invoke();
            return await http.SendAsync(request, completion, token).ConfigureAwait(false);
        }
        return await context.SendReservedAsync(http, request, completion, token, provider, model, quota, onSend)
            .ConfigureAwait(false);
    }

    protected abstract Task<HttpResponseMessage> SendReservedAsync(HttpClient http, HttpRequestMessage request,
        HttpCompletionOption completion, CancellationToken token, string provider, string model, IFreeQuotaTracker? quota,
        Action? onSend);
}

/// <summary>The free routes one run or one call lost to the cap of the job or to a 429.</summary>
internal sealed class FreeLimits
{
    /// <summary>Prefix of the failure of a run that left its work to another free route: it says nothing about the worker's health.</summary>
    internal const string NoRoute = "no_free_route";

    private readonly object _gate = new();
    private FreeLimit? _nearest;

    /// <summary>The one that comes back first; null when no route was lost.</summary>
    internal FreeLimit? Nearest
    {
        get { lock (_gate) return _nearest; }
    }

    internal void Add(FreeLimit? limit)
    {
        lock (_gate)
            if (limit is not null && (_nearest is null
                || (limit.RetryAt ?? DateTimeOffset.MaxValue) < (_nearest.RetryAt ?? DateTimeOffset.MaxValue)))
                _nearest = limit;
    }

    internal void AddRateLimit(string provider, string model, DateTimeOffset until) =>
        Add(new FreeLimit($"HTTP 429 ({provider}, {model})", until));

    /// <summary>
    /// Called when no free model is left. Null when that is not because of these limits, or the job does not enforce them: the
    /// failure is then reported as usual. Else the reason to end with, for another free route to take over; with none, the job
    /// is paused until the nearest return and <see cref="FreeCallContext.Refused"/> is thrown.
    /// </summary>
    internal string? Settle()
    {
        if (Nearest is not { } limit || FreeCallContext.Current is not { Enforcing: true } calls)
            return null;
        return calls.NoRouteLeft(limit)
            ? $"{NoRoute}: {limit.Detail}"
            : throw new FreeCallContext.Refused(calls.Token);
    }
}

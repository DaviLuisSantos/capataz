namespace Capataz.Core.Contracts;

/// <summary>What the workers see of the job's free call accounting; <c>FreeCallScope</c>, in Budget, implements it.</summary>
internal abstract class FreeCallContext
{
    private static readonly AsyncLocal<FreeCallContext?> Local = new();
    internal static FreeCallContext? Current => Local.Value;
    internal sealed class Refused(CancellationToken token) : OperationCanceledException(token);
    internal abstract bool Enforcing { get; }
    internal abstract bool Paused { get; }
    internal abstract CancellationToken Token { get; }
    internal abstract void Stop(string reason, DateTimeOffset? resumeAt = null);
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

    /// <summary>Sends directly without a context or for a paid call; otherwise the context reserves the call first.</summary>
    /// <param name="returnRateLimit">
    /// The caller has other models to try: it gets the 429 instead of the job being paused, records it, does not call that
    /// model again and calls <see cref="Stop"/> when none is left.
    /// </param>
    internal static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpRequestMessage request,
        HttpCompletionOption completion, CancellationToken token, string provider, string model, IFreeQuotaTracker? quota,
        bool free = true, Action? onSend = null, bool returnRateLimit = false)
    {
        var context = Current;
        if (context is null || !free)
        {
            onSend?.Invoke();
            return await http.SendAsync(request, completion, token).ConfigureAwait(false);
        }
        return await context.SendReservedAsync(http, request, completion, token, provider, model, quota, onSend, returnRateLimit)
            .ConfigureAwait(false);
    }

    protected abstract Task<HttpResponseMessage> SendReservedAsync(HttpClient http, HttpRequestMessage request,
        HttpCompletionOption completion, CancellationToken token, string provider, string model, IFreeQuotaTracker? quota,
        Action? onSend, bool returnRateLimit);
}

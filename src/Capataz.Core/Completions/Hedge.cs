using Capataz.Core.Workers;

namespace Capataz.Core.Completions;

/// <summary>
/// Runs equivalent attempts of one call in order, without waiting for a slow one to end: the next starts beside it and the
/// first good result wins.
/// </summary>
public static class Hedge
{
    /// <summary>The wait before the second attempt that the configuration asks for; infinite when the hedge is off.</summary>
    public static TimeSpan DelayOf(HedgeOptions? options) =>
        options is { Enabled: true } ? TimeSpan.FromSeconds(Math.Max(0, options.AfterSeconds)) : Timeout.InfiniteTimeSpan;

    /// <summary>
    /// A provider whose calls are paid, in money or in subscription quota: it only runs beside another when the first one
    /// is paid too. gemini and openrouter are free only while the configuration keeps them on free models.
    /// </summary>
    public static bool IsPaid(string provider, CapatazOptions options) => provider.Trim().ToLowerInvariant() switch
    {
        "claude" or "codex" or "dsh" or AnthropicOptions.ProviderName => true,
        "gemini" => !options.Gemini.FreeTierOnly,
        "openrouter" => options.OpenRouter.Models
            .Append(options.OpenRouter.RouterModel)
            .Append(options.OpenRouter.CriticModel)
            .Any(m => !string.IsNullOrWhiteSpace(m) && !OpenRouterLimits.IsFreeModel(m)),
        _ => false,
    };

    /// <summary>
    /// Starts the first attempt. Each time the one under way gives nothing good within <paramref name="after"/>, or some
    /// attempt ends badly before that, the next starts. The first good result is returned and the others are cancelled;
    /// with none, the last result is. An attempt that throws counts as a bad result, and its exception reaches the caller
    /// only when no attempt returned anything.
    /// </summary>
    /// <param name="after"><see cref="Timeout.InfiniteTimeSpan"/> = never two at once: the next starts when one ends badly.</param>
    public static async Task<T> RunAsync<T>(
        IReadOnlyList<Func<CancellationToken, Task<T>>> attempts, TimeSpan after, Func<T, bool> isGood, TimeProvider time,
        CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfZero(attempts.Count, nameof(attempts));

        var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new List<Task<T>>();
        try
        {
            var next = 0;
            Task<T>? last = null;
            running.Add(StartAsync(attempts[next++], stop.Token));
            while (running.Count > 0)
            {
                Task<T>? done;
                if (next < attempts.Count)
                {
                    using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    var delay = Task.Delay(after, time, waiting.Token);
                    done = await Task.WhenAny(running.Append<Task>(delay)).ConfigureAwait(false) as Task<T>;
                    await waiting.CancelAsync().ConfigureAwait(false);
                }
                else
                {
                    done = await Task.WhenAny(running).ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
                if (done is not null)
                {
                    running.Remove(done);
                    if (done.IsCompletedSuccessfully && isGood(done.Result))
                        return done.Result;
                    _ = done.Exception; // seen, even when another attempt decides the call
                    if (done.IsCompletedSuccessfully || last is not { IsCompletedSuccessfully: true })
                        last = done;
                }
                if (next < attempts.Count)
                    running.Add(StartAsync(attempts[next++], stop.Token));
            }
            return await last!.ConfigureAwait(false);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            var ended = EndAsync(running, stop);
            // A call stopped by its caller ends with its processes, as without a hedge; a loser is not waited for.
            if (ct.IsCancellationRequested)
                await ended.ConfigureAwait(false);
        }
    }

    /// <summary>What an attempt throws before its first await is a failed attempt too.</summary>
    private static async Task<T> StartAsync<T>(Func<CancellationToken, Task<T>> attempt, CancellationToken ct) =>
        await attempt(ct).ConfigureAwait(false);

    /// <summary>Waits for the cancelled attempts, whatever they end with, and releases their token.</summary>
    private static async Task EndAsync<T>(List<Task<T>> running, CancellationTokenSource stop)
    {
        try
        {
            await Task.WhenAll(running).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The answer already came from another attempt, or the caller gave up.
        }
        stop.Dispose();
    }
}

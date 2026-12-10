using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>
/// Primer sessions of the Claude lead (<see cref="LeadOptions.Primer"/>): one persisted `claude -p` session per stable
/// prompt prefix (rules, format, repository map of one commit) and set of flags. Planning calls fork it with
/// <c>--resume &lt;id&gt; --fork-session</c> and send only the job part, so the prefix is read from the prompt cache
/// (measured on 10/12/2026: a fork read 49 056 cached tokens and wrote 22; a fresh call with the same text wrote
/// 25 487). A primer lives in memory for <see cref="LeadOptions.PrimerTtlMinutes"/>; concurrent jobs wait for the one
/// being created instead of creating their own.
/// </summary>
public sealed class LeadPrimers
{
    /// <summary>Appended to the prefix in the primer call: the job comes in the forked call.</summary>
    public const string PrimerInstruction =
        "\nThis message only carries the context above; the job comes in the next message. Do not explore and call no tools now.\n";

    /// <param name="CostUsd">total_cost_usd of the primer call; forked calls report it again inside their own total.</param>
    public sealed record Entry(string SessionId, decimal CostUsd, DateTimeOffset CreatedAt);

    private sealed class Slot
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public Entry? Entry;
    }

    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;

    public LeadPrimers(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>The cache key: executable, every flag (they shape tools and system prompt) and the prefix text.</summary>
    public static string Key(string exe, IEnumerable<string> args, string prefix)
    {
        var text = exe + "\n" + string.Join("\u0001", args) + "\n" + prefix;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>
    /// The live primer for <paramref name="key"/>, creating it with <paramref name="create"/> when missing or older than
    /// <paramref name="ttl"/>. Created = this call made it (its job carries the primer's cost). A failed creation
    /// returns null and is retried by the next job.
    /// </summary>
    public async Task<(Entry? Entry, bool Created)> GetOrCreateAsync(string key, Func<Task<Entry?>> create, TimeSpan ttl)
    {
        var slot = _slots.GetOrAdd(key, _ => new Slot());
        await slot.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (slot.Entry is { } live && _time.GetUtcNow() - live.CreatedAt < ttl)
                return (live, false);
            slot.Entry = null;
            Entry? made;
            try { made = await create().ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { made = null; }
            if (made is null) return (null, false);
            slot.Entry = made with { CreatedAt = _time.GetUtcNow() };
            return (slot.Entry, true);
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    /// <summary>Drops a primer whose session the CLI no longer finds.</summary>
    public void Forget(Entry entry)
    {
        foreach (var slot in _slots.Values)
            if (ReferenceEquals(slot.Entry, entry) || slot.Entry?.SessionId == entry.SessionId)
                slot.Entry = null;
    }

    /// <summary>session_id and total_cost_usd of the result line of a primer call; null without a session id.</summary>
    public static Entry? ParseEntry(string output)
    {
        try
        {
            using var doc = JsonDocument.Parse(ClaudeWorker.ExtractResultJson(output));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("session_id", out var sid) || sid.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(sid.GetString()))
                return null;
            var cost = root.TryGetProperty("total_cost_usd", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetDecimal() : 0m;
            return new Entry(sid.GetString()!, cost, DateTimeOffset.MinValue);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The CLI could not resume the primer session.</summary>
    public static bool IsMissingSession(string output) =>
        output.Contains("No conversation found", StringComparison.OrdinalIgnoreCase)
        || output.Contains("session not found", StringComparison.OrdinalIgnoreCase)
        || output.Contains("No session found", StringComparison.OrdinalIgnoreCase);
}

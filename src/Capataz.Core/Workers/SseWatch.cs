using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Capataz.Core.Workers;

/// <summary>One event of a chat stream: the bytes as they came and what they say.</summary>
/// <param name="Real">
/// The model said something: text, reasoning, a tool call, the end or an error. A keep-alive, a blank line or the opening
/// event with only the role is not.
/// </param>
internal sealed record SseLine(byte[] Bytes, bool Real, string? Data, string? Model, string? Provider, JsonElement? Error);

/// <summary>
/// Reads a chat stream of an OpenAI-style API and gives up when it goes silent. Keep-alive comments do not count: a free
/// model that froze keeps sending them.
/// </summary>
internal static class SseWatch
{
    /// <summary>The stream sent nothing real for the whole limit.</summary>
    internal sealed class Stalled(bool started, TimeSpan limit) : Exception($"no answer for {limit.TotalSeconds:F0}s")
    {
        public bool Started { get; } = started;
        public TimeSpan Limit { get; } = limit;
    }

    /// <summary>A silence limit that is set again at each sign of life; zero or less = none.</summary>
    internal sealed class Limits : IDisposable
    {
        private readonly CancellationTokenSource _silence;
        private readonly CancellationTokenSource _linked;
        private readonly TimeSpan _first;
        private readonly TimeSpan _next;
        private bool _started;

        public Limits(int firstSeconds, int nextSeconds, TimeProvider time, CancellationToken ct)
        {
            _next = nextSeconds > 0 ? TimeSpan.FromSeconds(nextSeconds) : Timeout.InfiniteTimeSpan;
            _first = firstSeconds > 0 ? TimeSpan.FromSeconds(firstSeconds) : _next;
            _silence = new CancellationTokenSource(_first, time);
            _linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _silence.Token);
        }

        public CancellationToken Token => _linked.Token;
        public bool Expired => _silence.IsCancellationRequested;
        public Stalled Stall() => new(_started, _started ? _next : _first);

        public void Alive()
        {
            _started = true;
            _silence.CancelAfter(_next);
        }

        public void Dispose()
        {
            _linked.Dispose();
            _silence.Dispose();
        }
    }

    /// <summary>The lines of the stream, each with its line break.</summary>
    /// <exception cref="Stalled">The limit passed without a real event.</exception>
    public static async IAsyncEnumerable<SseLine> ReadAsync(
        Stream source, Limits limits, [EnumeratorCancellation] CancellationToken ct)
    {
        var pending = new List<byte>();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            int read;
            try
            {
                read = await source.ReadAsync(chunk, limits.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (limits.Expired && !ct.IsCancellationRequested
                && ex is OperationCanceledException or IOException or HttpRequestException)
            {
                throw limits.Stall();
            }
            if (read == 0)
                break;
            for (var from = 0; from < read;)
            {
                var end = Array.IndexOf(chunk, (byte)'\n', from, read - from);
                if (end < 0)
                {
                    pending.AddRange(chunk.AsSpan(from, read - from));
                    break;
                }
                pending.AddRange(chunk.AsSpan(from, end + 1 - from));
                from = end + 1;
                var line = Parse([.. pending]);
                pending.Clear();
                if (line.Real)
                    limits.Alive();
                yield return line;
            }
        }
        if (pending.Count > 0)
            yield return Parse([.. pending]);
    }

    internal static SseLine Parse(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes).Trim();
        if (!text.StartsWith("data:", StringComparison.Ordinal) || text[5..].Trim() is not { Length: > 0 } data)
            return new SseLine(bytes, false, null, null, null, null);
        if (data[0] != '{')
            return new SseLine(bytes, true, data, null, null, null);
        try
        {
            using var json = JsonDocument.Parse(data);
            var root = json.RootElement;
            var error = root.TryGetProperty("error", out var e) && e.ValueKind != JsonValueKind.Null ? e.Clone() : (JsonElement?)null;
            return new SseLine(bytes, error is not null || SaysSomething(root), data, Text(root, "model"), Text(root, "provider"), error);
        }
        catch (JsonException)
        {
            return new SseLine(bytes, true, data, null, null, null);
        }
    }

    private static bool SaysSomething(JsonElement root)
    {
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            return true;
        // Another kind of event (the Responses API, for one): what it means is not known here, so it counts.
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array)
            return true;
        foreach (var choice in choices.EnumerateArray())
        {
            if (choice.ValueKind != JsonValueKind.Object)
                continue;
            if (Text(choice, "finish_reason") is not null)
                return true;
            if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                continue;
            foreach (var field in delta.EnumerateObject())
                if (field.Name != "role" && field.Value.ValueKind switch
                {
                    JsonValueKind.String => field.Value.GetString()!.Length > 0,
                    JsonValueKind.Array => field.Value.GetArrayLength() > 0,
                    JsonValueKind.Object => true,
                    _ => false,
                })
                    return true;
        }
        return false;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

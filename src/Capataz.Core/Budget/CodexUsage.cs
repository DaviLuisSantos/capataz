using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Capataz.Core.Processes;
using Capataz.Core.Workers;

namespace Capataz.Core.Budget;

/// <summary>
/// Reads the Codex subscription limits from `codex app-server` (`account/rateLimits/read`), which makes no model call.
/// Cached like <see cref="ClaudeUsageReader"/>; each window has <c>Kind</c> "primary" or "secondary" and its duration in
/// <c>ResetsText</c>.
/// </summary>
public sealed class CodexUsageReader(Func<CancellationToken, Task<string>> fetch, TimeProvider time) : IUsageSource
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(30);

    private readonly UsageCache _cache = new(time, CacheFor, async _ =>
    {
        var (windows, error) = Parse(await fetch(CancellationToken.None).ConfigureAwait(false));
        return (windows, error, false);
    });

    public Task<ClaudeUsageStatus> GetAsync(CancellationToken ct) => _cache.GetAsync(ct);

    public ClaudeUsageStatus? Peek() => _cache.Peek();

    /// <summary>
    /// Runs the real app server and returns the line that answers the rate limits request. With a warm
    /// <paramref name="client"/> it asks that process instead of starting a new one.
    /// </summary>
    public static async Task<string> RunCodexAsync(
        string executable, string workingDirectory, CancellationToken ct, CodexAppServerClient? client = null)
    {
        if (client is not null)
            return await client.ReadRateLimitsAsync(ct).ConfigureAwait(false);

        var exe = ExecutableResolver.Resolve(executable)
            ?? throw new InvalidOperationException($"Executável '{executable}' não encontrado no PATH.");
        Directory.CreateDirectory(workingDirectory);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        // Not ProcessRunner: the server quits when stdin closes, so it stays open until the answer arrives.
        var psi = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
        };
        psi.ArgumentList.Add("app-server");

        using var process = new Process { StartInfo = psi };
        process.Start();
        try
        {
            // Drained and discarded, so that a full pipe cannot stall the server.
            process.BeginErrorReadLine();
            return await ConverseAsync(process.StandardInput, process.StandardOutput, ReplyTimeout, ct).ConfigureAwait(false);
        }
        finally
        {
            ProcessRunner.KillTree(process);
        }
    }

    /// <summary>
    /// The exchange with the app server, one JSON message per line: initialize, wait, then ask for the rate limits.
    /// </summary>
    public static async Task<string> ConverseAsync(TextWriter input, TextReader output, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try
        {
            await SendAsync("""{"id":1,"method":"initialize","params":{"clientInfo":{"name":"capataz","version":"1.0"}}}""")
                .ConfigureAwait(false);
            var (_, failure) = ReadReply(await ReplyAsync(1).ConfigureAwait(false));
            if (failure is not null) throw new InvalidOperationException(failure);

            await SendAsync("""{"method":"initialized"}""").ConfigureAwait(false);
            await SendAsync("""{"id":2,"method":"account/rateLimits/read"}""").ConfigureAwait(false);
            return await ReplyAsync(2).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("O codex demorou demais para responder o uso.");
        }

        // WaitAsync: reading or writing a process pipe does not honour cancellation on every platform.
        async Task SendAsync(string message)
        {
            await input.WriteAsync(message + "\n").WaitAsync(limit.Token).ConfigureAwait(false);
            await input.FlushAsync().WaitAsync(limit.Token).ConfigureAwait(false);
        }

        async Task<string> ReplyAsync(int id)
        {
            while (await output.ReadLineAsync().WaitAsync(limit.Token).ConfigureAwait(false) is { } line)
                if (IsReply(line, id))
                    return line;
            throw new InvalidOperationException("O codex encerrou antes de responder o uso.");
        }
    }

    /// <summary>Reads the answer of `account/rateLimits/read`.</summary>
    public static (IReadOnlyList<ClaudeUsageWindow> Windows, string? Error) Parse(string output)
    {
        try
        {
            var (result, failure) = ReadReply(output.Trim());
            if (failure is not null) return ([], failure);

            var windows = new List<ClaudeUsageWindow>();
            if (result is { ValueKind: JsonValueKind.Object } body
                && body.TryGetProperty("rateLimits", out var limits) && limits.ValueKind == JsonValueKind.Object)
            {
                foreach (var kind in (string[])["primary", "secondary"])
                {
                    if (!limits.TryGetProperty(kind, out var window) || window.ValueKind != JsonValueKind.Object
                        || Number(window, "usedPercent") is not { } used)
                        continue;
                    DateTimeOffset? resetsAt = Number(window, "resetsAt") is { } seconds
                        ? DateTimeOffset.FromUnixTimeSeconds((long)seconds)
                        : null;
                    var minutes = Number(window, "windowDurationMins");
                    var duration = minutes is { } m ? Duration((long)m) : null;
                    windows.Add(new ClaudeUsageWindow(kind, null, used, resetsAt, duration,
                        minutes is > 0 ? TimeSpan.FromMinutes(minutes.Value) : null));
                }
            }

            return windows.Count > 0
                ? (windows, null)
                : ([], "O codex não informou os limites (a conta usa assinatura?).");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            return ([], "O codex não respondeu o uso em JSON.");
        }
    }

    /// <summary>The result of a reply line, or the message of its error. The result outlives the parsed document.</summary>
    private static (JsonElement? Result, string? Failure) ReadReply(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
        {
            var message = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var m)
                ? m.ToString()
                : error.ToString();
            return (null, $"O codex recusou a leitura do uso: {message}");
        }

        return (root.TryGetProperty("result", out var result) ? result.Clone() : null, null);
    }

    /// <summary>Whether the line answers request <paramref name="id"/>; notifications and server requests are skipped.</summary>
    private static bool IsReply(string line, int id)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && !root.TryGetProperty("method", out _)
                && root.TryGetProperty("id", out var value)
                && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt32(out var n)
                && n == id;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static double? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

    private static string Duration(long minutes)
    {
        var (amount, unit) = minutes switch
        {
            > 0 when minutes % 1440 == 0 => (minutes / 1440, minutes == 1440 ? "dia" : "dias"),
            > 0 when minutes % 60 == 0 => (minutes / 60, minutes == 60 ? "hora" : "horas"),
            _ => (minutes, "min"),
        };
        return string.Create(CultureInfo.InvariantCulture, $"{amount} {unit}");
    }
}

using System.Text;
using System.Text.Json;
using Capataz.Core.Processes;

namespace Capataz.Core.Budget;

/// <summary>
/// Reads the Antigravity account quotas with `agy usage --json`, which makes no model call. Cached like
/// <see cref="ClaudeUsageReader"/>; each window has <c>Kind</c> "session" (5 hours) or "week" and its model group in
/// <c>Scope</c>. A null answer from <c>fetch</c> means Antigravity is not configured: no windows and no error.
/// </summary>
public sealed class AntigravityUsageReader(Func<CancellationToken, Task<string?>> fetch, TimeProvider time) : IUsageSource
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(1);

    // An `agy` that treats "usage" as a prompt would spend quota on every poll: a billed answer is final.
    private readonly UsageCache _cache = new(time, CacheFor, async _ =>
        await fetch(CancellationToken.None).ConfigureAwait(false) is { } output ? Parse(output) : ([], null, false));

    public Task<ClaudeUsageStatus> GetAsync(CancellationToken ct) => _cache.GetAsync(ct);

    public ClaudeUsageStatus? Peek() => _cache.Peek();

    /// <summary>Runs the real command and returns its JSON output.</summary>
    public static async Task<string> RunAgyAsync(string executable, string workingDirectory, CancellationToken ct)
    {
        var exe = ExecutableResolver.Resolve(executable)
            ?? throw new InvalidOperationException($"Executável '{executable}' não encontrado no PATH.");
        Directory.CreateDirectory(workingDirectory);
        var spec = new ProcessSpec
        {
            FileName = exe,
            Arguments = ["usage", "--json"],
            WorkingDirectory = workingDirectory,
            StandardInput = "",
        };
        var stdout = new StringBuilder();
        var result = await ProcessRunner.RunAsync(
            spec,
            line =>
            {
                if (line.Stream == OutputStream.StdOut) stdout.AppendLine(line.Text);
                return ValueTask.CompletedTask;
            },
            TimeSpan.FromSeconds(60),
            ct).ConfigureAwait(false);
        if (result.TimedOut) throw new InvalidOperationException("O agy demorou demais para responder o uso.");
        return stdout.ToString();
    }

    /// <summary>Reads the JSON of `agy usage --json`. <c>Billed</c>: the call reached a model.</summary>
    public static (IReadOnlyList<ClaudeUsageWindow> Windows, string? Error, bool Billed) Parse(string output)
    {
        try
        {
            using var doc = JsonDocument.Parse(output.Trim());
            var root = doc.RootElement;
            if (root.TryGetProperty("num_turns", out var turns) && turns.TryGetInt32(out var n) && n > 0)
                return ([], "Esta versão do agy não tem o comando usage.", true);

            var windows = new List<ClaudeUsageWindow>();
            foreach (var group in root.GetProperty("command").GetProperty("data").GetProperty("groups").EnumerateArray())
            {
                var scope = group.GetProperty("name").GetString() ?? "";
                if (scope.EndsWith(" models", StringComparison.OrdinalIgnoreCase))
                    scope = scope[..^" models".Length];
                foreach (var bucket in group.GetProperty("buckets").EnumerateArray())
                {
                    if (bucket.TryGetProperty("disabled", out var disabled) && disabled.ValueKind == JsonValueKind.True)
                        continue;
                    var kind = Text(bucket, "window") switch { "5h" => "session", "weekly" => "week", _ => null };
                    if (kind is null || !bucket.TryGetProperty("remaining_fraction", out var remaining)
                        || remaining.ValueKind != JsonValueKind.Number)
                        continue;
                    // A window not yet started reports the Unix epoch.
                    DateTimeOffset? resetsAt = DateTimeOffset.TryParse(Text(bucket, "reset_time"),
                        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal,
                        out var reset) && reset > DateTimeOffset.UnixEpoch ? reset : null;
                    var used = Math.Clamp((1 - remaining.GetDouble()) * 100, 0, 100);
                    windows.Add(new ClaudeUsageWindow(kind, scope, used, resetsAt, null, ClaudeUsageWindow.DurationOf(kind)));
                }
            }

            return windows.Count > 0
                ? (windows, null, false)
                : ([], "O agy não informou os limites.", false);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return ([], "O agy não respondeu o uso em JSON.", false);
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

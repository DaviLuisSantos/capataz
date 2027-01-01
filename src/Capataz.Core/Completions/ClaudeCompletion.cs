using System.Text;
using System.Text.Json;
using Capataz.Core.Processes;
using Capataz.Core.Workers;

namespace Capataz.Core.Completions;

/// <summary>`claude -p` without tools; with images, only the Read tool, to open them.</summary>
public sealed class ClaudeCompletion(string configured) : ITextCompletion
{
    public string Name => "claude";

    public bool IsAvailable => Unavailable(null) is null;

    public string? Unavailable(string? executable) => CliCompletion.Missing(executable, configured);

    public bool AcceptsImages => true;

    public static IReadOnlyList<string> Arguments(string schema, string? model, IReadOnlyList<CompletionImage>? images = null)
    {
        List<string> args = ["-p", "--output-format", "json"];
        if (!string.IsNullOrWhiteSpace(model)) args.AddRange(["--model", model]);
        args.AddRange(["--json-schema", schema, "--tools", images is { Count: > 0 } ? "Read" : ""]);
        foreach (var folder in (images ?? []).Select(i => Path.GetDirectoryName(Path.GetFullPath(i.Path))!).Distinct())
            args.AddRange(["--add-dir", folder]);
        args.AddRange(["--safe-mode", "--no-session-persistence"]);
        return args;
    }

    public async Task<TextCompletionResult> CompleteAsync(TextCompletionRequest request, CancellationToken ct)
    {
        var images = request.Images ?? [];
        if (images.FirstOrDefault(i => !File.Exists(i.Path)) is { } absent)
            return TextCompletionResult.Skipped($"image '{absent.Path}' was not found");

        var exe = CliCompletion.Resolve(request, configured, out var missing);
        if (exe is null)
            return TextCompletionResult.Skipped(missing);

        var stdout = new StringBuilder();
        var run = await CliCompletion.RunAsync(
            exe, Arguments(request.JsonSchema, request.Model, images), CliCompletion.Folder(request),
            WithImages(request.Prompt, images),
            line => stdout.AppendLine(line), request.Timeout, ct,
            ClaudeEnvironment.Overrides(stablePrefix: request.StablePrefix)).ConfigureAwait(false);

        var result = Parse(stdout.ToString(), run.ExitCode, request.Model, (long)run.Duration.TotalMilliseconds);
        return CliCompletion.Interrupted(run.TimedOut, run.Cancelled, request.Timeout) is { } interrupted
            ? result with { Success = false, Json = null, Raw = null, Error = interrupted }
            : result;
    }

    private static string WithImages(string prompt, IReadOnlyList<CompletionImage> images) =>
        images.Count == 0
            ? prompt
            : $"{prompt}\n\nRead these image files with the Read tool before answering:\n"
                + string.Join('\n', images.Select(i => Path.GetFullPath(i.Path)));

    /// <summary>Reads the result envelope; the usage is kept even when the answer cannot be.</summary>
    public static TextCompletionResult Parse(string output, int exitCode, string? model, long durationMs)
    {
        var result = new TextCompletionResult(false, null, null, null, null,
            exitCode == 0 && !string.IsNullOrWhiteSpace(output) ? output : null, model, durationMs);
        var unreadable = $"answer was not readable JSON (exit {exitCode})";
        try
        {
            using var doc = JsonDocument.Parse(ClaudeWorker.ExtractResultJson(output));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return result with { Error = "output was not a JSON object" };

            result = WithUsage(result, root);
            if (exitCode != 0 || root.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True)
            {
                var said = root.TryGetProperty("result", out var message) && message.ValueKind == JsonValueKind.String
                    ? message.GetString()
                    : null;
                return result with
                {
                    Error = WorkerFailures.SaysLoginExpired(said) ? WorkerFailures.ClaudeLoginExpired : $"call failed (exit {exitCode})",
                };
            }
            if (root.TryGetProperty("structured_output", out var structured) && structured.ValueKind == JsonValueKind.Object)
                return result with { Success = true, Json = structured.GetRawText() };
            if (!root.TryGetProperty("result", out var answer) || answer.ValueKind != JsonValueKind.String)
                return result with { Error = "answer had neither structured_output nor result" };

            var json = JsonText.Extract(answer.GetString()!);
            using var readable = JsonDocument.Parse(json);
            return result with { Success = true, Json = json };
        }
        catch (JsonException)
        {
            return result with { Error = unreadable };
        }
    }

    private static TextCompletionResult WithUsage(TextCompletionResult result, JsonElement root) => result with
    {
        Usage = root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object ? ClaudeWorker.Tokens(u) : null,
        CostUsd = root.TryGetProperty("total_cost_usd", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetDecimal() : null,
        Model = root.TryGetProperty("modelUsage", out var m) && m.ValueKind == JsonValueKind.Object
            ? m.EnumerateObject().Select(p => p.Name).FirstOrDefault() ?? result.Model
            : result.Model,
        DurationMs = root.TryGetProperty("duration_ms", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetInt64(out var ms)
            ? ms
            : result.DurationMs,
        Turns = root.TryGetProperty("num_turns", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var turns)
            ? turns
            : null,
    };
}

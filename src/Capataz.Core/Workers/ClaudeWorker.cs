using System.Text.Json;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>Facts extracted from the single JSON document printed by `claude -p --output-format json`.</summary>
public sealed record ClaudeWorkerOutput(
    bool IsError,
    string? Message,
    TokenUsage? Tokens,
    decimal? CostUsd);

/// <summary>
/// Worker that runs `claude -p` inside the worktree, editing only (or just reading, for a question). It is the escalation
/// rung of the repair ladder and is also in the <see cref="WorkerRegistry"/>, where the router can pick it; the default
/// worker lists leave it out, so the lead only gets it when a request names it.
/// </summary>
public sealed class ClaudeWorker(ClaudeWorkerOptions options) : IWorker, IExecutableWorker
{
    /// <summary>Built-in tools the worker may use: file editing and search only, no shell, no network.</summary>
    internal const string AllowedTools = "Read,Edit,Write,Glob,Grep";

    /// <summary>Tools of a read-only task: nothing that changes a file.</summary>
    internal const string ReadOnlyTools = "Read,Glob,Grep";

    internal const string DeniedTools = "Bash,PowerShell,WebFetch,WebSearch";

    public string Name => "claude";

    public string Executable => options.Executable;

    /// <summary>Builds the argument list. The prompt is sent on stdin, never as an argument.</summary>
    public static IReadOnlyList<string> BuildArguments(
        ClaudeWorkerOptions options, string workingDirectory, WorkerSettings? settings = null, bool readOnly = false)
    {
        var args = new List<string>
        {
            "-p",
            "--output-format", "json",
        };
        if (!readOnly) args.AddRange(["--permission-mode", "acceptEdits"]);
        args.AddRange(
        [
            "--restricted",
            "--tools", readOnly ? ReadOnlyTools : AllowedTools,
            "--disallowedTools", DeniedTools,
            "--add-dir", workingDirectory,
            "--no-session-persistence",
        ]);
        if (options.Lean) args.Add("--safe-mode");
        var model = string.IsNullOrWhiteSpace(settings?.Model) ? options.Model : settings.Model;
        if (!string.IsNullOrWhiteSpace(model)) args.AddRange(["--model", model]);
        if (!string.IsNullOrWhiteSpace(settings?.Effort)) args.AddRange(["--effort", settings.Effort]);
        return args;
    }

    public async Task<WorkerResult> RunAsync(
        string workingDirectory,
        string prompt,
        TimeSpan timeLimit,
        Func<OutputLine, ValueTask> onProgress,
        CancellationToken cancellationToken,
        WorkerSettings? settings = null)
    {
        var exe = ExecutableResolver.Resolve(options.Executable)
            ?? throw new InvalidOperationException($"Claude executable '{options.Executable}' was not found on PATH.");
        workingDirectory = RealPath.Resolve(workingDirectory);

        var spec = new ProcessSpec
        {
            FileName = exe,
            Arguments = BuildArguments(options, workingDirectory, settings, WorkerPrompts.IsReadOnly(prompt)),
            WorkingDirectory = workingDirectory,
            StandardInput = WorkerPrompts.EnsureEditOnly(prompt),
            // Force the subscription login; an API key in the environment would bill the API instead.
            Environment = ClaudeEnvironment.Overrides(),
        };

        var stdout = new System.Text.StringBuilder();
        var stderr = new System.Text.StringBuilder();
        var result = await ProcessRunner.RunAsync(
            spec,
            line =>
            {
                (line.Stream == OutputStream.StdOut ? stdout : stderr).AppendLine(line.Text);
                return onProgress(line);
            },
            timeLimit,
            cancellationToken).ConfigureAwait(false);

        if (result.TimedOut || result.Cancelled)
            return new WorkerResult(result.ExitCode, null, null, result.TimedOut, result.Cancelled, result.Duration);

        var parsed = Parse(stdout.ToString(), stderr.ToString());
        var exitCode = result.ExitCode;
        if (parsed.IsError && exitCode == 0) exitCode = 1;
        return new WorkerResult(exitCode, parsed.Tokens, parsed.Message, false, false, result.Duration, parsed.CostUsd);
    }

    /// <summary>Parses the final JSON of `claude -p --output-format json`. Never throws.</summary>
    public static ClaudeWorkerOutput Parse(string output, string? stderr = null)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(ExtractJson(output));
        }
        catch (JsonException)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? output : stderr;
            return new ClaudeWorkerOutput(true, Clip($"Claude output was not JSON: {detail}"), null, null);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new ClaudeWorkerOutput(true, "Claude output was not a JSON object.", null, null);

            var isError = root.TryGetProperty("is_error", out var ie) && ie.ValueKind == JsonValueKind.True;
            var message = root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;

            TokenUsage? tokens = null;
            if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
            {
                var input = Long(u, "input_tokens");
                var create = Long(u, "cache_creation_input_tokens");
                var read = Long(u, "cache_read_input_tokens");
                tokens = new TokenUsage(input + create + read, read, create, Long(u, "output_tokens"), 0);
            }

            decimal? cost = null;
            if (root.TryGetProperty("total_cost_usd", out var c) && c.ValueKind == JsonValueKind.Number)
                cost = c.GetDecimal();

            return new ClaudeWorkerOutput(isError, message, tokens, cost);
        }
    }

    private static long Long(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    private static string ExtractJson(string output)
    {
        var text = output.Trim();
        if (text.StartsWith('{')) return text;
        return text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith('{')) ?? text;
    }

    private static string Clip(string? s)
    {
        s = (s ?? "").Trim();
        return s.Length > 1000 ? s[..1000] + "..." : s;
    }
}

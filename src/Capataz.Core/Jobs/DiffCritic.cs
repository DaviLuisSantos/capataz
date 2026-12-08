using System.Text;
using System.Text.Json;
using Capataz.Core.Events;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

public sealed record CriticRequest(
    string RepoPath,
    string Prompt,
    string Diff,
    string ExecutedWorker,
    string? Branch = null);

public interface IDiffCritic
{
    Task<CriticReview?> ReviewAsync(CriticRequest request, CancellationToken ct);
}

/// <summary>
/// Read-only cross-model diff reviewer. Chooses a reviewer CLI different from the worker that implemented the change
/// when possible and parses structured findings; missing executables or CLI errors never fail the job.
/// </summary>
public sealed class DiffCritic(IOptions<CapatazOptions> options, ILogger<DiffCritic>? logger = null, TimeProvider? time = null) : IDiffCritic
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    private static readonly string ReviewSchema = JsonSerializer.Serialize(new
    {
        type = "object",
        additionalProperties = false,
        properties = new Dictionary<string, object>
        {
            ["approved"] = new { type = "boolean" },
            ["summary"] = new { type = "string" },
            ["findings"] = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    additionalProperties = false,
                    properties = new Dictionary<string, object>
                    {
                        ["severity"] = new { type = "string", @enum = new[] { "blocking", "warning", "note" } },
                        ["file"] = new { type = "string" },
                        ["message"] = new { type = "string" },
                    },
                    required = new[] { "severity", "file", "message" },
                },
            },
        },
        required = new[] { "approved", "summary", "findings" },
    });

    public async Task<CriticReview?> ReviewAsync(CriticRequest request, CancellationToken ct)
    {
        var o = options.Value;
        var critic = o.Critic;
        var provider = ChooseProvider(request.ExecutedWorker, critic,
            w => ModelFamilies.Of(WorkerDefaults.Resolve(w, o), null));
        if (string.IsNullOrWhiteSpace(request.Diff))
            return new CriticReview(true, "Nenhuma alteração para revisar.", [], provider, 0);

        var exeName = !string.IsNullOrWhiteSpace(critic.Executable)
            ? critic.Executable!
            : provider.ToLowerInvariant() switch
            {
                "codex" => o.CodexExecutable,
                "claude" => o.Lead.Executable,
                "dsh" => o.Dsh.Executable,
                _ => provider,
            };

        var exe = ExecutableResolver.Resolve(exeName);
        if (exe is null)
        {
            logger?.LogInformation("DiffCritic skipped: executable '{Exe}' for provider '{Provider}' not found.", exeName, provider);
            return null;
        }

        var prompt = BuildPrompt(request, critic.MaxDiffChars);
        var started = _time.GetTimestamp();
        var timeout = TimeSpan.FromSeconds(Math.Max(5, critic.TimeoutSeconds));
        try
        {
            var rawJson = provider.ToLowerInvariant() switch
            {
                "codex" => await RunCodexAsync(exe, request.RepoPath, prompt, critic.Model, timeout, ct).ConfigureAwait(false),
                "claude" => await RunClaudeAsync(exe, request.RepoPath, prompt, critic.Model ?? o.Lead.Model, timeout, ct).ConfigureAwait(false),
                "dsh" => await RunDshAsync(exe, request.RepoPath, prompt, timeout, ct).ConfigureAwait(false),
                _ => null,
            };

            var elapsed = (long)_time.GetElapsedTime(started).TotalMilliseconds;
            if (string.IsNullOrWhiteSpace(rawJson))
                return null;
            return ParseReview(rawJson, provider, elapsed);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "DiffCritic ({Provider}) failed; continuing without review findings.", provider);
            return null;
        }
    }

    public static string ChooseProvider(string executedWorker, CriticOptions critic)
    {
        var primary = critic.Provider?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(primary)) primary = "codex";
        if (!string.Equals(primary, executedWorker, StringComparison.OrdinalIgnoreCase))
            return primary;

        var fallback = critic.FallbackProvider?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(fallback) && !string.Equals(fallback, executedWorker, StringComparison.OrdinalIgnoreCase))
            return fallback;

        return primary;
    }

    /// <summary>
    /// Prefers the fallback when the primary is of the executed worker's family and the fallback is not; otherwise the
    /// rule by name applies.
    /// </summary>
    public static string ChooseProvider(string executedWorker, CriticOptions critic, Func<string, string> familyOf)
    {
        var primary = critic.Provider?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(primary)) primary = "codex";
        var fallback = critic.FallbackProvider?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(fallback))
        {
            var executed = familyOf(executedWorker);
            if (string.Equals(familyOf(primary), executed, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(familyOf(fallback), executed, StringComparison.OrdinalIgnoreCase))
                return fallback;
        }

        return ChooseProvider(executedWorker, critic);
    }

    internal static string BuildPrompt(CriticRequest request, int maxDiffChars)
    {
        var diff = request.Diff.Length > maxDiffChars && maxDiffChars > 0
            ? request.Diff[..maxDiffChars] + "\n...[diff truncated]..."
            : request.Diff;

        var sb = new StringBuilder();
        sb.AppendLine("You are an independent senior code reviewer examining the git diff produced by a coding agent.");
        sb.AppendLine("Identify only real bugs, regressions, security issues, missing edge cases, or violated requirements.");
        sb.AppendLine("Set approved=false only if there is at least one 'blocking' finding.");
        sb.AppendLine();
        sb.AppendLine("## Original request");
        sb.AppendLine(request.Prompt.Trim());
        sb.AppendLine();
        sb.AppendLine("## Diff");
        sb.AppendLine("```diff");
        sb.AppendLine(diff);
        sb.AppendLine("```");
        return sb.ToString();
    }

    public static CriticReview? ParseReview(string raw, string provider, long durationMs)
    {
        try
        {
            var json = DshLead.ExtractJson(raw);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (root.TryGetProperty("structured_output", out var structured) && structured.ValueKind == JsonValueKind.Object)
                root = structured;
            else if (root.TryGetProperty("result", out var resultEl) && resultEl.ValueKind == JsonValueKind.String
                && resultEl.GetString() is { Length: > 0 } inner)
            {
                using var innerDoc = JsonDocument.Parse(DshLead.ExtractJson(inner));
                return ParseObject(innerDoc.RootElement, provider, durationMs);
            }

            return ParseObject(root, provider, durationMs);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static CriticReview? ParseObject(JsonElement root, string provider, long durationMs)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;
        var approved = root.TryGetProperty("approved", out var app) && app.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? app.GetBoolean()
            : true;
        var summary = root.TryGetProperty("summary", out var sum) && sum.ValueKind == JsonValueKind.String
            ? sum.GetString()?.Trim() ?? ""
            : "";

        var findings = new List<CriticFinding>();
        if (root.TryGetProperty("findings", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var severity = item.TryGetProperty("severity", out var s) && s.ValueKind == JsonValueKind.String
                    ? s.GetString()?.Trim().ToLowerInvariant() ?? "note"
                    : "note";
                if (severity is not ("blocking" or "warning" or "note"))
                    severity = "note";
                var file = item.TryGetProperty("file", out var f) && f.ValueKind == JsonValueKind.String
                    ? f.GetString()?.Trim() ?? ""
                    : "";
                var msg = item.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString()?.Trim() ?? ""
                    : "";
                if (msg.Length > 0)
                    findings.Add(new CriticFinding(severity, file, msg));
            }
        }

        return new CriticReview(approved, summary, findings, provider, durationMs);
    }

    private static async Task<string?> RunCodexAsync(
        string exe, string repoPath, string prompt, string? model, TimeSpan timeout, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N");
        var schemaPath = Path.Combine(Path.GetTempPath(), $"capataz-critic-schema-{id}.json");
        var outputPath = Path.Combine(Path.GetTempPath(), $"capataz-critic-out-{id}.json");
        try
        {
            await File.WriteAllTextAsync(schemaPath, ReviewSchema, ct).ConfigureAwait(false);
            var repo = RealPath.Resolve(repoPath);
            var args = new List<string>
            {
                "exec", "--json", "-s", "read-only", "--skip-git-repo-check", "--ephemeral",
                "--output-schema", schemaPath, "-o", outputPath, "-C", repo,
            };
            if (!string.IsNullOrWhiteSpace(model)) { args.Add("-m"); args.Add(model); }
            args.Add("-");

            var acc = new CodexRunAccumulator();
            var result = await ProcessRunner.RunAsync(
                new ProcessSpec { FileName = exe, Arguments = args, WorkingDirectory = repo, StandardInput = prompt },
                line => { if (line.Stream == OutputStream.StdOut) acc.Add(line.Text); return ValueTask.CompletedTask; },
                timeout, ct).ConfigureAwait(false);

            if (result.TimedOut || result.Cancelled || result.ExitCode != 0)
                return null;
            return File.Exists(outputPath)
                ? await File.ReadAllTextAsync(outputPath, ct).ConfigureAwait(false)
                : acc.FinalMessage;
        }
        finally
        {
            try { File.Delete(schemaPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { File.Delete(outputPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<string?> RunClaudeAsync(
        string exe, string repoPath, string prompt, string? model, TimeSpan timeout, CancellationToken ct)
    {
        var args = new List<string> { "-p", "--output-format", "json", "--json-schema", ReviewSchema, "--tools", "", "--safe-mode", "--no-session-persistence" };
        if (!string.IsNullOrWhiteSpace(model)) { args.Add("--model"); args.Add(model); }

        var stdout = new StringBuilder();
        var result = await ProcessRunner.RunAsync(
            new ProcessSpec
            {
                FileName = exe,
                Arguments = args,
                WorkingDirectory = RealPath.Resolve(repoPath),
                StandardInput = prompt,
                Environment = ClaudeEnvironment.Overrides(),
            },
            line => { if (line.Stream == OutputStream.StdOut) stdout.AppendLine(line.Text); return ValueTask.CompletedTask; },
            timeout, ct).ConfigureAwait(false);

        return result.TimedOut || result.Cancelled || result.ExitCode != 0 ? null : stdout.ToString();
    }

    private static async Task<string?> RunDshAsync(
        string exe, string repoPath, string prompt, TimeSpan timeout, CancellationToken ct)
    {
        var sb = new StringBuilder(prompt);
        sb.AppendLine().AppendLine("Respond ONLY with a single JSON object matching this schema:").AppendLine(ReviewSchema);
        var acc = new DshRunAccumulator(new ModelPrice());
        var result = await ProcessRunner.RunAsync(
            new ProcessSpec
            {
                FileName = exe,
                Arguments = ["--profile", "headless", "--json", "--permission-mode", "read-only", "--approval-policy", "never", "-"],
                WorkingDirectory = RealPath.Resolve(repoPath),
                StandardInput = sb.ToString(),
            },
            line => { if (line.Stream == OutputStream.StdOut) acc.Add(line.Text, DateTimeOffset.UtcNow); return ValueTask.CompletedTask; },
            timeout, ct).ConfigureAwait(false);

        return result.TimedOut || result.Cancelled || (result.ExitCode != 0 && !acc.FinalSeen) ? null : acc.FinalMessage;
    }
}

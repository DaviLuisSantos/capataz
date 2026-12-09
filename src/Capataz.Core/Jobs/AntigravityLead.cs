using System.Text;
using Capataz.Core.Events;
using Capataz.Core.Processes;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>Plans with `agy --mode=plan`, which reads the repository and never edits it.</summary>
public sealed class AntigravityLead(AntigravityLeadOptions options) : ILead
{
    public string Name => "antigravity";

    public async Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
    {
        var model = !string.IsNullOrWhiteSpace(request.Model) ? request.Model : options.Model;
        var exe = ExecutableResolver.Resolve(options.Executable);
        if (exe is null)
            return Fail($"Lead executable '{options.Executable}' was not found on PATH.", 0, model);

        var repo = RealPath.Resolve(request.RepoPath);
        var spec = new ProcessSpec
        {
            FileName = exe,
            Arguments = BuildArguments(request, model),
            WorkingDirectory = repo,
            StandardInput = LeadPrompt.Build(request),
        };

        var stdout = new List<string>();
        var stderr = new StringBuilder();
        var result = await ProcessRunner.RunAsync(
            spec,
            line =>
            {
                if (line.Stream == OutputStream.StdOut) stdout.Add(line.Text);
                else stderr.AppendLine(line.Text);
                return ValueTask.CompletedTask;
            },
            TimeSpan.FromSeconds(options.TimeoutSeconds),
            ct).ConfigureAwait(false);

        var ms = (long)result.Duration.TotalMilliseconds;
        if (result.Cancelled) return Fail("Lead was cancelled.", ms, model);
        if (result.TimedOut) return Fail($"Lead timed out after {options.TimeoutSeconds}s.", ms, model);

        return Parse(stdout, result.ExitCode, stderr.ToString(), ms, model);
    }

    /// <summary>The argument list of the lead. The prompt is sent on stdin.</summary>
    public static IReadOnlyList<string> BuildArguments(LeadRequest request, string? model)
    {
        var args = new List<string> { "--mode=plan" };
        if (!string.IsNullOrWhiteSpace(model)) args.Add($"--model={model.Trim()}");
        args.AddRange(["--output-format", "stream-json", "--json-schema", PlanSchema.For(request.AllowedWorkers)]);
        return args;
    }

    /// <summary>Parses the stream-json of `agy`: the plan is the JSON in <c>result.response</c>.</summary>
    public static LeadResult Parse(IEnumerable<string> lines, int exitCode, string stderr, long durationMs, string? model)
    {
        var run = AntigravityStream.Parse(lines);
        var usage = new LeadUsage(run.Tokens, null, durationMs, model, false, run.Turns > 0 ? run.Turns : null, "antigravity");

        if (string.IsNullOrWhiteSpace(run.FinalText))
            return new LeadResult(null, $"Lead stream ended without a result (exit {exitCode}): {Clip(stderr)}".TrimEnd(' ', ':'), usage);
        if (exitCode != 0 || (run.Status is not null && !string.Equals(run.Status, "SUCCESS", StringComparison.OrdinalIgnoreCase)))
            return new LeadResult(null, $"Lead failed (exit {exitCode}, status {run.Status ?? "unknown"}): {Clip(run.FinalText)}", usage);

        return LeadPlanParser.FromJson(ExtractJson(run.FinalText), usage);
    }

    /// <summary>The text without code fences; with prose around the plan, the slice from the first '{' to the last '}'.</summary>
    internal static string ExtractJson(string text)
    {
        var json = LeadPlanParser.StripFences(text);
        if (json.StartsWith('{')) return json;
        var start = json.IndexOf('{');
        var end = json.LastIndexOf('}');
        return start >= 0 && end > start ? json[start..(end + 1)] : json;
    }

    private static string Clip(string? s)
    {
        s = (s ?? "").Trim();
        return s.Length > 1000 ? s[..1000] + "..." : s;
    }

    private static LeadResult Fail(string error, long ms, string? model) =>
        new(null, error, new LeadUsage(null, null, ms, model, false, null, "antigravity"));
}

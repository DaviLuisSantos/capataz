using System.Text;
using System.Text.RegularExpressions;
using Capataz.Core.Events;
using Capataz.Core.Processes;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>Plans with `agy --mode=plan`, which reads the repository and never edits it.</summary>
public sealed class AntigravityLead(AntigravityLeadOptions options, AntigravityOptions? shared = null) : ILead
{
    private const int ReasonChars = 300;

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
            Arguments = BuildArguments(request, model, shared),
            WorkingDirectory = repo,
            StandardInput = Prefix(shared) + LeadPrompt.Build(request),
        };

        Regex? failOn = null;
        if (!string.IsNullOrWhiteSpace(shared?.FailOnOutput))
        {
            try
            {
                failOn = new Regex(shared.FailOnOutput, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            }
            catch (ArgumentException e)
            {
                return Fail($"Lead FailOnOutput is not a valid regular expression: {e.Message}", 0, model);
            }
        }

        var stdout = new List<string>();
        var stderr = new StringBuilder();
        string? failure = null;
        var result = await ProcessRunner.RunAsync(
            spec,
            async line =>
            {
                if (failOn is not null && failure is null && MatchReason(failOn, line.Text) is { } matched)
                    failure = matched;
                if (line.Stream == OutputStream.StdOut)
                {
                    stdout.Add(line.Text);
                    if (request.OnLine is { } onLine) await onLine(line.Text).ConfigureAwait(false);
                }
                else stderr.AppendLine(line.Text);
            },
            TimeSpan.FromSeconds(options.TimeoutSeconds),
            ct).ConfigureAwait(false);

        var ms = (long)result.Duration.TotalMilliseconds;
        if (result.Cancelled) return Fail("Lead was cancelled.", ms, model);
        if (result.TimedOut) return Fail($"Lead timed out after {options.TimeoutSeconds}s.", ms, model);
        if (failure is not null) return Fail($"Lead failed: {failure}", ms, model);

        return Parse(stdout, result.ExitCode, stderr.ToString(), ms, model);
    }

    /// <summary>The argument list of the lead. The prompt is sent on stdin.</summary>
    public static IReadOnlyList<string> BuildArguments(LeadRequest request, string? model, AntigravityOptions? shared = null)
    {
        var args = new List<string> { "--mode=plan" };
        if (!string.IsNullOrWhiteSpace(model)) args.Add($"--model={model.Trim()}");
        args.AddRange(["--output-format", "stream-json", "--json-schema", PlanSchema.For(request.AllowedWorkers)]);
        if (!string.IsNullOrWhiteSpace(shared?.PermissionsJson))
            args.AddRange(["--settings", shared.PermissionsJson]);
        return args;
    }

    private static string Prefix(AntigravityOptions? shared) =>
        string.IsNullOrWhiteSpace(shared?.Instructions) ? "" : shared.Instructions.Trim() + "\n\n";

    private static string? MatchReason(Regex pattern, string text)
    {
        try
        {
            var match = pattern.Match(text);
            if (!match.Success) return null;
            var group = match.Groups["reason"];
            var found = group.Success ? group.Value : match.Value;
            return found.Length <= ReasonChars ? found : found[..ReasonChars] + "…";
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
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

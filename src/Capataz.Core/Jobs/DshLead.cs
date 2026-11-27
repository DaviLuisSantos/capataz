using System.Text;
using Capataz.Core.Events;
using Capataz.Core.Processes;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

public sealed class DshLeadOptions
{
    public string Executable { get; set; } = "dsh";

    /// <summary>DeepSeek model the dsh agent runs for the plan (the dsh profile default is the Flash model).</summary>
    public string Model { get; set; } = "deepseek-v4-pro";

    public int MaxSteps { get; set; } = 60;

    public int TimeoutSeconds { get; set; } = 300;

    public ModelPrice Price { get; set; } = new();
}

/// <summary>
/// Plans with `dsh --profile headless` in the read-only permission preset, on a model chosen through a
/// `--patch` overlay. dsh has no output schema, so the schema goes in the prompt and the parser checks the answer.
/// </summary>
public sealed class DshLead(DshLeadOptions options, TimeProvider? time = null) : ILead
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public string Name => "dsh";

    public async Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
    {
        var exe = ExecutableResolver.Resolve(options.Executable);
        if (exe is null)
            return Fail($"Lead executable '{options.Executable}' was not found on PATH.", 0);

        // A Claude model name (the escalation model) means nothing to dsh.
        var model = request.Model is { } m && m.StartsWith("deepseek", StringComparison.OrdinalIgnoreCase) ? m : options.Model;
        var patchPath = Path.Combine(Path.GetTempPath(), $"capataz-lead-dsh-{Guid.NewGuid():N}.yml");
        try
        {
            await File.WriteAllTextAsync(patchPath, PatchYaml(model), ct).ConfigureAwait(false);
            var repo = RealPath.Resolve(request.RepoPath);
            var spec = new ProcessSpec
            {
                FileName = exe,
                Arguments =
                [
                    "--profile", "headless", "--patch", patchPath, "--json",
                    "--permission-mode", "read-only", "--approval-policy", "never", "-",
                ],
                WorkingDirectory = repo,
                StandardInput = BuildPrompt(request),
            };

            var acc = new DshRunAccumulator(options.Price);
            string? lastError = null;
            var stepLimitHit = false;
            using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var result = await ProcessRunner.RunAsync(
                spec,
                line =>
                {
                    if (line.Stream == OutputStream.StdOut)
                    {
                        acc.Add(line.Text, _time.GetUtcNow());
                        if (!stepLimitHit && acc.Steps > options.MaxSteps)
                        {
                            stepLimitHit = true;
                            stepCts.Cancel();
                        }
                    }
                    else if (line.Text.StartsWith("dsh: ", StringComparison.Ordinal))
                    {
                        lastError = line.Text;
                    }
                    return ValueTask.CompletedTask;
                },
                TimeSpan.FromSeconds(options.TimeoutSeconds),
                stepCts.Token).ConfigureAwait(false);

            var ms = (long)result.Duration.TotalMilliseconds;
            var usage = new LeadUsage(acc.Usage, acc.EstimatedCostUsd ?? 0m, ms, model, false, acc.Steps, Name);
            if (ct.IsCancellationRequested) return new LeadResult(null, "Lead was cancelled.", usage);
            if (stepLimitHit) return new LeadResult(null, $"Lead hit the step limit ({options.MaxSteps}) before producing a plan.", usage);
            if (result.TimedOut) return new LeadResult(null, $"Lead timed out after {options.TimeoutSeconds}s.", usage);
            if (result.ExitCode != 0 && !acc.FinalSeen)
                return new LeadResult(null, $"Lead failed (exit {result.ExitCode}): {Clip(lastError)}", usage);
            if (string.IsNullOrWhiteSpace(acc.FinalMessage))
                return new LeadResult(null, "Lead wrote no plan.", usage);

            return LeadPlanParser.FromJson(ExtractJson(acc.FinalMessage), usage);
        }
        finally
        {
            try { File.Delete(patchPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    internal static string PatchYaml(string model) =>
        "- id: agent-default-model\n  config:\n    provider: deepseek-official\n    model: " + model + "\n";

    internal static string BuildPrompt(LeadRequest request)
    {
        var sb = new StringBuilder(LeadPrompt.Build(request));
        sb.AppendLine();
        sb.AppendLine("Required schema of your final answer (JSON Schema). Your final message must be only this JSON object, with no text or code fences around it:");
        sb.AppendLine(PlanSchema.ForStrict(request.AllowedWorkers));
        return sb.ToString();
    }

    /// <summary>The JSON object in the answer: fences are stripped, and text around the outermost braces is dropped.</summary>
    internal static string ExtractJson(string text)
    {
        var t = LeadPlanParser.StripFences(text);
        var start = t.IndexOf('{');
        var end = t.LastIndexOf('}');
        return start >= 0 && end > start ? t[start..(end + 1)] : t;
    }

    private static string Clip(string? s)
    {
        s = (s ?? "").Trim();
        return s.Length > 1000 ? s[..1000] + "..." : s;
    }

    private LeadResult Fail(string error, long ms) =>
        new(null, error, new LeadUsage(null, 0m, ms, options.Model, false, null, Name));
}

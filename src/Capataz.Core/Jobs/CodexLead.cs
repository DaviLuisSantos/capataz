using System.Text;
using Capataz.Core.Completions;
using Capataz.Core.Events;
using Capataz.Core.Processes;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

public sealed class CodexLeadOptions
{
    /// <summary>Executable name or path. On Windows "codex" resolves to the npm shim codex.cmd.</summary>
    public string Executable { get; set; } = "codex";

    public string? Model { get; set; }

    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// Prices the tokens of the call (<c>Capataz:CodexPrice</c>): an estimate counted as subscription equivalent, since
    /// Codex runs on the subscription. Null leaves the cost at zero.
    /// </summary>
    public ModelPrice? Price { get; set; }

    public TimeProvider Time { get; set; } = TimeProvider.System;
}

/// <summary>Plans with `codex exec` in a read-only sandbox, with a strict output schema. It never edits the repository.</summary>
public sealed class CodexLead(CodexLeadOptions options) : ILead
{
    public string Name => "codex";

    public string? ConfiguredModel(CapatazOptions root) => root.Lead.CodexModel;

    public async Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
    {
        var exe = ExecutableResolver.Resolve(options.Executable);
        if (exe is null)
            return Fail($"Lead executable '{options.Executable}' was not found on PATH.", 0);

        var id = Guid.NewGuid().ToString("N");
        var schemaPath = Path.Combine(Path.GetTempPath(), $"capataz-lead-schema-{id}.json");
        var outputPath = Path.Combine(Path.GetTempPath(), $"capataz-lead-out-{id}.json");
        try
        {
            await File.WriteAllTextAsync(schemaPath, PlanSchema.ForStrict(request.AllowedWorkers), ct).ConfigureAwait(false);

            var repo = RealPath.Resolve(request.RepoPath);
            var args = new List<string>
            {
                "exec", "--json", "-s", "read-only", "--skip-git-repo-check", "--ephemeral",
                "--output-schema", schemaPath, "-o", outputPath, "-C", repo,
            };
            var model = !string.IsNullOrWhiteSpace(request.Model) ? request.Model : options.Model;
            if (!string.IsNullOrWhiteSpace(model)) { args.Add("-m"); args.Add(model); }
            args.Add("-");

            var spec = new ProcessSpec
            {
                FileName = exe,
                Arguments = args,
                WorkingDirectory = repo,
                StandardInput = LeadPrompt.Build(request),
            };

            var acc = new CodexRunAccumulator();
            var stderr = new StringBuilder();
            var result = await ProcessRunner.RunAsync(
                spec,
                line =>
                {
                    if (line.Stream == OutputStream.StdOut) acc.Add(line.Text);
                    else stderr.AppendLine(line.Text);
                    return ValueTask.CompletedTask;
                },
                TimeSpan.FromSeconds(options.TimeoutSeconds),
                ct).ConfigureAwait(false);

            var ms = (long)result.Duration.TotalMilliseconds;
            var usage = new LeadUsage(acc.Usage, EstimatedCost(acc.Usage), ms, model, false, null, "codex");
            if (result.Cancelled) return new LeadResult(null, "Lead was cancelled.", usage);
            if (result.TimedOut) return new LeadResult(null, $"Lead timed out after {options.TimeoutSeconds}s.", usage);
            if (result.ExitCode != 0)
                return new LeadResult(null, $"Lead failed (exit {result.ExitCode}): {Clip(acc.Error ?? stderr.ToString())}", usage);

            string json;
            try
            {
                json = File.Exists(outputPath) ? await File.ReadAllTextAsync(outputPath, ct).ConfigureAwait(false) : "";
            }
            catch (IOException e)
            {
                return new LeadResult(null, $"Lead output file could not be read: {e.Message}", usage);
            }
            if (string.IsNullOrWhiteSpace(json))
                json = acc.FinalMessage ?? "";
            if (string.IsNullOrWhiteSpace(json))
                return new LeadResult(null, $"Lead wrote no plan. {Clip(acc.Error ?? stderr.ToString())}".Trim(), usage);

            return LeadPlanParser.FromJson(JsonText.StripFences(json), usage);
        }
        finally
        {
            TryDelete(schemaPath);
            TryDelete(outputPath);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string Clip(string? s)
    {
        s = (s ?? "").Trim();
        return s.Length > 1000 ? s[..1000] + "..." : s;
    }

    private LeadResult Fail(string error, long ms) =>
        new(null, error, new LeadUsage(null, 0m, ms, options.Model, false, null, "codex"));

    /// <summary>The estimated cost of the tokens at <see cref="CodexLeadOptions.Price"/>; zero without a price or tokens.</summary>
    private decimal EstimatedCost(TokenUsage? tokens) =>
        tokens is null || options.Price is not { } price
            ? 0m
            : PriceCalculator.Cost(price, tokens.CachedInputTokens, Math.Max(0, tokens.InputTokens - tokens.CachedInputTokens),
                tokens.OutputTokens, options.Time.GetUtcNow());
}

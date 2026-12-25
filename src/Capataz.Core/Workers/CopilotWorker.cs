using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>
/// GitHub Copilot CLI as a worker, over its Agent Client Protocol server (<c>copilot --acp</c>). The conversation,
/// the worktree confinement and the permission answers are the <see cref="AcpWorker"/>'s; this class adds what only
/// Copilot has: <c>--model</c> and <c>--reasoning-effort</c> on the command line (its ACP session lists only "auto"),
/// a per-run AI credit cap and <c>--deny-tool write</c> for read-only tasks. Each run starts its own process, since those
/// flags belong to the process. Tokens come from the ACP prompt answer when Copilot reports them; <c>--usage-output-file</c>
/// cannot be combined with <c>--acp</c>.
/// </summary>
public sealed class CopilotWorker(CopilotOptions options, TimeProvider? time = null) : IWorker, IExecutableWorker, IWorkerDefaults
{
    public const string WorkerName = "copilot";

    public string Name => WorkerName;
    public string Executable => options.Executable;
    public string? DefaultModel => WorkerValues.Clean(options.Model);
    public string? DefaultEffort => null;

    /// <summary>
    /// Restriction of the Copilot process (Sandbox); null or mode off changes nothing. In the sandbox GH_TOKEN and
    /// GITHUB_TOKEN are not inherited: Copilot signs in with <c>copilot login</c> or COPILOT_GITHUB_TOKEN.
    /// </summary>
    public SandboxOptions? Sandbox { get; init; }

    /// <summary>Seconds Copilot gets to end its session once its input is closed; it takes longer than 2 s.</summary>
    private const int CloseGraceSeconds = 10;

    /// <summary>How Copilot ends a turn that failed (unavailable model, quota, rate limit) while still answering the prompt.</summary>
    private const string ExecutionFailed = "Error: Execution failed:";

    public async Task<WorkerResult> RunAsync(
        string workingDirectory,
        string prompt,
        TimeSpan timeLimit,
        Func<OutputLine, ValueTask> onProgress,
        CancellationToken cancellationToken,
        WorkerSettings? settings = null)
    {
        // The model goes on the command line; the ACP session/set_model is not used.
        var acp = new AcpWorker(Name, AcpOptions(prompt, settings), time) { Sandbox = Sandbox };
        var result = await acp.RunAsync(workingDirectory, prompt, timeLimit,
            onProgress, cancellationToken, settings is null ? null : settings with { Model = null }).ConfigureAwait(false);
        return WithFailure(result);
    }

    /// <summary>
    /// A turn Copilot ended with "Error: Execution failed: ..." as its answer fails the run with that text as the reason,
    /// so the classifier sees the quota, rate limit or unavailable model.
    /// </summary>
    public static WorkerResult WithFailure(WorkerResult result)
    {
        if (result.FailureReason is not null || result.FinalMessage is not { } message)
            return result;
        var at = message.IndexOf(ExecutionFailed, StringComparison.Ordinal);
        if (at < 0)
            return result;
        var reason = message[at..].Split('\n', 2)[0].Trim();
        return result with { FailureReason = $"copilot {reason}", ExitCode = result.ExitCode == 0 ? 1 : result.ExitCode };
    }

    /// <summary>The ACP options of one run: <c>--acp</c>, the model, effort, cap and read-only denial.</summary>
    public AcpWorkerOptions AcpOptions(string prompt, WorkerSettings? settings)
    {
        List<string> args = ["--acp"];
        if ((WorkerValues.Clean(settings?.Model) ?? DefaultModel) is { } model)
            args.AddRange(["--model", model]);
        if (WorkerValues.Clean(settings?.Effort) is { } effort)
            args.AddRange(["--reasoning-effort", effort]);
        if (options.MaxAiCredits is > 0 and var credits)
            args.AddRange(["--max-ai-credits", credits.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        if (WorkerPrompts.IsReadOnly(prompt))
            args.AddRange(["--deny-tool", "write"]);
        args.AddRange(options.Arguments);

        return new AcpWorkerOptions
        {
            Executable = options.Executable,
            Arguments = args,
            TimeoutSeconds = options.TimeoutSeconds > 0 ? options.TimeoutSeconds : null,
            Pooled = false,
            CloseGraceSeconds = CloseGraceSeconds,
        };
    }
}

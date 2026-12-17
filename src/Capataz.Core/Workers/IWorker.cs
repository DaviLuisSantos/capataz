using System.Text.RegularExpressions;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>A coding agent that edits files in a working directory. It never runs the verification.</summary>
public interface IWorker
{
    string Name { get; }

    /// <param name="workingDirectory">Isolated worktree the worker may edit.</param>
    /// <param name="prompt">Task instructions.</param>
    /// <param name="timeLimit">Hard limit; on expiry the whole process tree is killed.</param>
    /// <param name="onProgress">Receives each raw output line as it arrives.</param>
    Task<WorkerResult> RunAsync(
        string workingDirectory,
        string prompt,
        TimeSpan timeLimit,
        Func<OutputLine, ValueTask> onProgress,
        CancellationToken cancellationToken,
        WorkerSettings? settings = null);
}

/// <summary>The model and effort a worker uses when a run asks for none; null when it leaves them to its CLI.</summary>
public interface IWorkerDefaults
{
    string? DefaultModel { get; }
    string? DefaultEffort { get; }
}

public static class WorkerValues
{
    /// <summary>The trimmed value, or null when there is none.</summary>
    public static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>Per-run overrides of the worker's model and effort; null keeps the worker's configuration.</summary>
/// <param name="Session">
/// Identity of the job the run belongs to. A worker that keeps conversations (Codex app-server) may continue the
/// previous run of the same session in the same folder instead of starting over; null = always a fresh run.
/// </param>
/// <param name="Steering">
/// Corrections a person sends while the run is going (<c>/corrigir</c>); a worker that can apply them in its running
/// session accepts them (see <see cref="WorkerSteering"/>), the others are restarted by the orchestrator.
/// </param>
/// <param name="McpServers">MCP servers resolved for this run (from the workspace's allowlist); null/empty = none.</param>
/// <param name="ChatMode">True for a chat run: read-only local tools, no edit-only instruction.</param>
/// <param name="McpApproval">Where the run asks the user about an MCP tool; null = what is not pre-approved is refused.</param>
public sealed record WorkerSettings(string? Model = null, string? Effort = null, string? Session = null, WorkerSteering? Steering = null, IReadOnlyList<ResolvedMcpServer>? McpServers = null, bool ChatMode = false, McpApprovalEndpoint? McpApproval = null);

/// <summary>An MCP server already resolved (name + connection facts) for a single run.</summary>
public sealed record ResolvedMcpServer(
    string Name,
    string Type,
    string? Url = null,
    IReadOnlyDictionary<string, string>? Headers = null,
    string? Command = null,
    IReadOnlyList<string>? Args = null,
    IReadOnlyDictionary<string, string>? Env = null,
    IReadOnlyList<string>? ReadTools = null,
    bool Trusted = false);

/// <summary>The address and the secret of the approval server of one run.</summary>
public sealed record McpApprovalEndpoint(string Url, string Token);

public sealed record WorkerResult(
    int ExitCode,
    TokenUsage? Tokens,
    string? FinalMessage,
    bool TimedOut,
    bool Cancelled,
    TimeSpan Duration,
    decimal? EstimatedCostUsd = null,
    bool StepLimitHit = false,
    string? ErrorTail = null,
    string? FailureReason = null,
    Capataz.Core.Budget.QuotaDelta? Quota = null);

/// <summary>Failure reasons that other components match on.</summary>
public static class WorkerFailures
{
    /// <summary>Warning of a task that succeeded without changing any file.</summary>
    public const string NoChangesWarning = "no files changed";

    /// <summary>Prefix of the failure of a run whose output matched <c>Command:FailOnOutput</c> (a denied permission).</summary>
    public const string Denied = "worker_denied";

    /// <summary>Prefix of a task failure caused by the worker's step limit; the partial work is committed on the branch.</summary>
    public const string MaxSteps = "max_steps";

    /// <summary>Prefix of a failure caused by repeated tool/output loops or inactivity.</summary>
    public const string Stuck = "stuck_loop";

    /// <summary>Warning of a task delivered although the worker hit its step limit.</summary>
    public const string StepLimitWarning = "step limit reached: partial work delivered";

    /// <summary>
    /// Failure kind of a job stopped because a worker's provider account had no balance left and no other worker could
    /// take over: a repair or a planned retry would be refused the same way until the account is topped up.
    /// </summary>
    public const string OutOfCredit = "worker_out_of_credit";

    private static readonly Regex OutOfCreditPattern = new(
        @"insufficient[ _-]?(balance|quota|credits?|funds)|credit balance is too low|exceeded your current quota|billing hard limit",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Text that says the balance itself is empty, even next to a per-minute limit.</summary>
    private static readonly Regex EmptyBalancePattern = new(
        @"insufficient[ _-]?(balance|credits?)|credit balance is too low",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>A per-minute or per-second limit, as in "input tokens per minute" or "RequestsPerMinute".</summary>
    private static readonly Regex ShortLimitPattern = new(
        @"per[ _-]?(minute|second)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>A daily limit, which is not a short one even if the text also mentions a per-minute limit.</summary>
    private static readonly Regex DailyLimitPattern = new(
        @"per[ _-]?day|daily",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Whether the text describes a per-minute/per-second limit that clears in moments, not an empty balance or a daily limit.</summary>
    public static bool SaysShortLimit(string? reason) =>
        reason is not null && ShortLimitPattern.IsMatch(reason)
        && !EmptyBalancePattern.IsMatch(reason) && !DailyLimitPattern.IsMatch(reason);

    /// <summary>Whether a failure reason (which carries the worker's stderr tail) says the provider account is empty.</summary>
    public static bool SaysOutOfCredit(string? reason) =>
        reason is not null && OutOfCreditPattern.IsMatch(reason) && !SaysShortLimit(reason);
}

public static class WorkerPrompts
{
    public const string EditOnly =
        "<instruction: only edit files; do not run tests, builds or any command that compiles or executes the project>";

    public const string ReadOnly =
        "<instruction: read-only task; do not create or change any file; do not run tests, builds or any command that compiles or executes the project; reply with the answer as your final message>";

    public static bool IsReadOnly(string prompt) => prompt.Contains(ReadOnly, StringComparison.Ordinal);

    /// <summary>Appends the edit-only instruction unless the prompt already carries it or is read-only.</summary>
    public static string EnsureEditOnly(string prompt) =>
        IsReadOnly(prompt) || prompt.Contains(EditOnly, StringComparison.Ordinal)
            ? prompt
            : prompt.TrimEnd() + "\n\n" + EditOnly;
}

/// <param name="CacheWrite5mInputTokens">Part of <paramref name="CacheWriteInputTokens"/> written with the 5-minute TTL; null when the provider does not say.</param>
/// <param name="CacheWrite1hInputTokens">Part of <paramref name="CacheWriteInputTokens"/> written with the 1-hour TTL (priced higher); null when the provider does not say.</param>
public sealed record TokenUsage(
    long InputTokens,
    long CachedInputTokens,
    long CacheWriteInputTokens,
    long OutputTokens,
    long ReasoningOutputTokens,
    long? CacheWrite5mInputTokens = null,
    long? CacheWrite1hInputTokens = null)
{
    public long TotalTokens => InputTokens + OutputTokens;

    public TokenUsage Add(TokenUsage other) => new(
        InputTokens + other.InputTokens,
        CachedInputTokens + other.CachedInputTokens,
        CacheWriteInputTokens + other.CacheWriteInputTokens,
        OutputTokens + other.OutputTokens,
        ReasoningOutputTokens + other.ReasoningOutputTokens,
        Sum(CacheWrite5mInputTokens, other.CacheWrite5mInputTokens),
        Sum(CacheWrite1hInputTokens, other.CacheWrite1hInputTokens));

    private static long? Sum(long? a, long? b) => a is null && b is null ? null : (a ?? 0) + (b ?? 0);
}

public sealed class WorkerRegistry(IEnumerable<IWorker> workers)
{
    // Later registrations win, so tests can override a worker by name.
    private readonly Dictionary<string, IWorker> _byName = workers
        .GroupBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<string> Names => _byName.Keys;

    public IWorker? Find(string name) => _byName.GetValueOrDefault(name);
}

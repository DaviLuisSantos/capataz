using System.Text.RegularExpressions;
using Capataz.Core.Contracts;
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

/// <summary>Worker que usa outro modelo ou esforço por padrão numa conversa.</summary>
public interface IChatModelDefault
{
    string? DefaultChatModel { get; }
    string? DefaultChatEffort => null;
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
/// <param name="Commands">
/// The commands the run may execute; null = whatever the worker allows by itself. Enforced by the workers that run the
/// commands themselves (gemini); the others only read it in the prompt.
/// </param>
/// <param name="ReadFolder">A folder besides the working one the run may read; only claude honours it.</param>
/// <param name="McpApproval">Where the run asks the user about an MCP tool; null = what is not pre-approved is refused.</param>
/// <param name="AllowWebSearch">True to allow built-in WebSearch on read-only runs when the worker options also enable it.</param>
/// <param name="NoFiles">True for a chat with no folder and no attachments: there is nothing to read, so claude gets no file tools.</param>
/// <param name="CompileCheck">
/// Compiles what the run changed so far and says the result, for a worker that runs its tools inside Capataz; null = not offered.
/// </param>
public sealed record WorkerSettings(string? Model = null, string? Effort = null, string? Session = null,
    WorkerSteering? Steering = null, IReadOnlyList<ResolvedMcpServer>? McpServers = null, bool ChatMode = false,
    McpApprovalEndpoint? McpApproval = null,
    string? ResumeSession = null,   // id da sessão a retomar (fork); null = sessão nova
    bool KeepSession = false,       // a execução deve guardar a sessão e devolver o id
    bool StreamText = false,        // o texto da resposta deve sair em pedaços, enquanto é escrito
    string? WarmKey = null,         // workspace cujo processo pré-aquecido a primeira mensagem pode usar (não entra nos argumentos)
    CommandPolicy? Commands = null,
    string? ReadFolder = null,
    bool AllowWebSearch = false,
    bool NoFiles = false,
    Func<CancellationToken, Task<string>>? CompileCheck = null,
    IReadOnlyList<PromptImage>? Images = null);   // só para um worker que aceita imagens no pedido (ACP com Vision)

/// <summary>An image file sent with a prompt; <paramref name="Mime"/> is its content type (image/png).</summary>
public sealed record PromptImage(string Path, string Mime);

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

/// <summary>
/// The address and the secret of the approval server of one run. <paramref name="Adopt"/> lets the run answer the
/// requests of a process started by an earlier run, which carries that run's secret (until the returned handle is disposed).
/// </summary>
public sealed record McpApprovalEndpoint(string Url, string Token, Func<string, IDisposable>? Adopt = null);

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
    QuotaDelta? Quota = null,
    string? SessionId = null,        // id da sessão desta execução
    bool SessionCompacted = false,   // o CLI compactou a sessão durante a execução
    bool SessionUnusable = false,    // a retomada falhou antes de o agente começar (sessão inexistente ou de outra conta)
    ApiCallMetrics? ApiCalls = null,
    bool LoopDetected = false);

/// <summary>Worker que guarda a sessão de uma execução e sabe retomá-la.</summary>
public interface ISessionWorker { bool ResumesSessions { get; } }

/// <summary>Worker that can continue the conversation of a run it just made with the given settings.</summary>
public interface IResumableWorker
{
    bool CanResume(WorkerSettings? settings);

    /// <summary>
    /// The worker only takes a correction inside its running session when the run keeps it
    /// (<see cref="WorkerSettings.KeepSession"/>); otherwise a correction restarts it.
    /// </summary>
    bool SteersOnlyKeptSessions => false;

    /// <summary>No later run will continue <paramref name="sessionId"/>: what the worker holds in memory for it may go.</summary>
    void ForgetSession(string sessionId) { }
}

/// <summary>Failure reasons that other components match on.</summary>
public static class WorkerFailures
{
    /// <summary>Warning of a task that succeeded without changing any file.</summary>
    public const string NoChangesWarning = "no files changed";

    /// <summary>The warning of a task whose worker did what was asked outside the repository: only the worker says it was done.</summary>
    public const string DoneOutsideWarning = "done outside the repository, not verified";

    /// <summary>
    /// Prefix of the failure of a change task whose worker changed nothing, not even when sent back in the same session
    /// (<see cref="TrajectoryOptions.MaxNoChangeNudges"/>): the same worker is not worth another turn.
    /// </summary>
    public const string NoChangesConfirmed = "no_changes_confirmed";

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

    /// <summary>
    /// Failure of a Claude call refused because the CLI has no valid login. Only the user can sign in again. The web and
    /// the CLI translate this text, so it is compared and stored as it is.
    /// </summary>
    public const string ClaudeLoginExpired =
        "The Claude login expired. Run /login in the Claude CLI to sign in again, then retry.";

    private static readonly string[] LoginCues =
        ["login expired", "run /login", "please login", "please log in", "token expired", "re-authenticate", "claude auth login"];

    /// <summary>
    /// Whether the text is a CLI asking for a sign-in: "Login expired · Run /login to sign in again" or
    /// "Not logged in · Please run /login" or "Run `claude auth login` to sign in again". A rejected build or verification quotes the user's code, so it never is; nor
    /// is the "session expired" of a session that cannot be resumed.
    /// </summary>
    public static bool SaysLoginExpired(string? reason)
    {
        if (reason is null
            || reason.StartsWith("build failed", StringComparison.OrdinalIgnoreCase)
            || reason.StartsWith("verification ", StringComparison.OrdinalIgnoreCase))
            return false;
        return LoginCues.Any(c => reason.Contains(c, StringComparison.OrdinalIgnoreCase))
            || (reason.Contains("session expired", StringComparison.OrdinalIgnoreCase)
                && !ClaudeWorker.IsSessionUnusable(reason));
    }

    private static readonly Regex OutOfCreditPattern = new(
        @"insufficient[ _-]?(balance|quota|credits?|funds)|credit balance is too low|exceeded your current quota|billing hard limit"
        + @"|credits are depleted|prepayment credits",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Text that says the balance itself is empty, even next to a per-minute limit.</summary>
    private static readonly Regex EmptyBalancePattern = new(
        @"insufficient[ _-]?(balance|credits?)|credit balance is too low|credits are depleted|prepayment credits",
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

    /// <summary>Whether the failure reason is a permission denial (as opposed to a provider error).</summary>
    public static bool IsPermissionDenial(string? reason) =>
        reason is not null && (reason.StartsWith("ACP worker ", StringComparison.OrdinalIgnoreCase)
            || reason.StartsWith("permission check failed", StringComparison.OrdinalIgnoreCase));
}

public static class WorkerPrompts
{
    public const string EditOnly =
        "<instruction: only edit files; do not run tests, builds or any command that compiles or executes the project (the tool capataz_check_compile, when you have it, is allowed)>";

    /// <summary>Sent in the same session to a worker that ended a change task without changing any file or saying why.</summary>
    public const string NoChangeNudge =
        "You ended without changing any file in the repository. If the task asks for a change there, it is not done: make the concrete change now. "
        + "If it asked for an action outside the repository and you did it, do not do it again and create no file about it: "
        + "say what you did now and, apart from it, what was already done before, and end with the line STATUS: done_outside - <what you did>. "
        + "If no edit is possible, say exactly what blocks it and end with the line STATUS: no_change - <why>.";

    public const string ReadOnly =
        "<instruction: read-only task; do not create or change any file; do not run tests, builds or any command that compiles or executes the project; reply with the answer as your final message>";

    /// <summary>The system prompt of a chat, for the CLIs that would otherwise send the one of a code agent.</summary>
    public const string ChatSystem =
        "You are the assistant of a chat in Capataz. Answer in the language of the message, directly and to the point, in Markdown. "
        + "Your file tools, when you have them, only read: open a file only when the message needs it, and never say you changed one. "
        + "When you do not know something, say so; never make up facts, sources or the contents of a file.";

    public static bool IsReadOnly(string prompt) => prompt.Contains(ReadOnly, StringComparison.Ordinal);

    /// <summary>Appends the edit-only instruction unless the prompt already carries it or is read-only.</summary>
    public static string EnsureEditOnly(string prompt) =>
        IsReadOnly(prompt) || prompt.Contains(EditOnly, StringComparison.Ordinal)
            ? prompt
            : prompt.TrimEnd() + "\n\n" + EditOnly;

    /// <summary>
    /// The prompt of a run as the worker reads it: a chat only reads, and its prompt does not say so. The workers that tell
    /// a read-only run by its prompt (codex, dsh, opencode) call this first, or a chat would run with write access.
    /// </summary>
    public static string ForRun(string prompt, WorkerSettings? settings) =>
        settings?.ChatMode != true || IsReadOnly(prompt) ? prompt : prompt.TrimEnd() + "\n\n" + ReadOnly;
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

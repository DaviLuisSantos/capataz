using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Capataz.Core.Routing;

namespace Capataz.Core;

/// <summary>Settings of the unified route selector (<c>Capataz:Router:Multidimensional</c>).</summary>
public sealed class MultidimensionalRoutingOptions
{
    /// <summary>"legacy", "shadow" (default: records divergences, changes nothing) or "active".</summary>
    public string Mode { get; set; } = RoutingModes.Shadow;
    /// <summary>Names of <see cref="RouteAction"/>; empty with Mode=active means all actions.</summary>
    public List<string> ActiveActions { get; set; } = [];
    public double CriticalReservePercent { get; set; } = 92;
    public double IdleShadowPrice { get; set; } = 0.08;
    public double BaseShadowPrice { get; set; } = 0.35;
    public double ShadowSteepness { get; set; } = 2.2;
    public double CacheAffinityBonus { get; set; } = 0.08;
    /// <summary>Conservative reservation (5-hour window) when the quota weights are not fitted.</summary>
    public double DefaultFiveHourPoints { get; set; } = 2.0;
    public double DefaultSevenDayPoints { get; set; } = 0.3;
    public Dictionary<string, double> EffortMultipliers { get; set; } = new(StringComparer.OrdinalIgnoreCase)
        { ["none"] = 0.8, ["minimal"] = 0.8, ["low"] = 1.0, ["medium"] = 1.5, ["high"] = 2.4, ["xhigh"] = 3.5, ["max"] = 3.5 };
    /// <summary>Multiplier when the effort is not set (the worker's implicit level).</summary>
    public double ImplicitEffortMultiplier { get; set; } = 1.15;

    /// <summary>
    /// Quality prior (0–1) of a worker, by a part of the model name: <c>QualityPriors:claude:opus = 0.88</c>, with
    /// <c>*</c> for the worker's other models. The longest part found in the model wins. A worker or model without one
    /// keeps the built-in prior (0.6, +0.08 for a non-free second model). History still moves it toward what was seen.
    /// </summary>
    public Dictionary<string, Dictionary<string, double>> QualityPriors { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = new() { ["*"] = 0.80, ["sonnet"] = 0.80, ["opus"] = 0.88 },
        ["codex"] = new() { ["*"] = 0.80, ["luna"] = 0.76, ["terra"] = 0.82 },
        ["gemini"] = new() { ["*"] = 0.76, ["hydrogen"] = 0.80, ["carbon"] = 0.72 },
        ["dsh"] = new() { ["*"] = 0.68, ["flash"] = 0.64, ["v4-pro"] = 0.74 },
        ["agy-claude"] = new() { ["*"] = 0.76 },
        ["agy-gemini"] = new() { ["*"] = 0.72 },
        ["copilot"] = new() { ["*"] = 0.70 },
        ["opencode"] = new() { ["*"] = 0.50, ["nemotron"] = 0.56, ["gemma"] = 0.52, ["openrouter/free"] = 0.48 },
    };
    public int CacheBonusFullTokens { get; set; } = 30_000;

    public Dictionary<string, Dictionary<string, double>> ModelCostWeights { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = new(StringComparer.OrdinalIgnoreCase) { ["haiku"] = 0.25, ["sonnet"] = 1.0, ["opus"] = 2.5 },
        ["dsh"] = new(StringComparer.OrdinalIgnoreCase) { ["flash"] = 0.4, ["pro"] = 1.0 },
        ["gemini"] = new(StringComparer.OrdinalIgnoreCase) { ["hydrogen"] = 0.4, ["carbon"] = 1.0 },
        ["codex"] = new(StringComparer.OrdinalIgnoreCase) { ["luna"] = 0.7, ["terra"] = 1.0 }
    };

    public Dictionary<string, double> ComplexityQualityFloors { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        [Complexities.Trivial] = 0.65,
        [Complexities.Simple] = 0.72,
        [Complexities.Moderate] = 0.78,
        [Complexities.Complex] = 0.86
    };
    public Dictionary<string, ActionPolicyOptions> Actions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsActiveFor(RouteAction a) =>
        string.Equals(Mode, RoutingModes.Active, StringComparison.OrdinalIgnoreCase)
        && (ActiveActions.Count == 0 || ActiveActions.Any(n => string.Equals(n, a.ToString(), StringComparison.OrdinalIgnoreCase)));
}

public sealed class ActionPolicyOptions
{
    public string? DefaultEffort { get; set; }
    public string? MaxEffort { get; set; }
    public double? MinQualityFloor { get; set; }
    public bool? Protected { get; set; }
    public bool? RequireDistinctFamily { get; set; }
    public bool? EscalateEffortBeforeFamily { get; set; }
    public double? LatencyWeight { get; set; }
    public bool? WeighAllEfforts { get; set; }
    public bool? WeighAllModels { get; set; }
}

public sealed class CapatazOptions
{
    public const string Section = "Capataz";

    /// <summary>"auto" | "multi" | "claude-only" (see <see cref="Profiles"/>).</summary>
    public string Profile { get; set; } = Profiles.Auto;

    /// <summary>Catalog of MCP servers workspaces can select by name (see <see cref="McpServerConfig"/>). Secrets here are never exposed by the API.</summary>
    public Dictionary<string, McpServerConfig> McpServers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Unified catalog of model providers (see <see cref="ProviderConfig"/>). Replaces the per-provider sections.</summary>
    public Dictionary<string, ProviderConfig> Providers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Overrides the data directory (default: %LOCALAPPDATA%\Capataz or ~/.local/share/capataz).</summary>
    public string? DataDirectory { get; set; }

    public int MaxConcurrency { get; set; } = 6;

    /// <summary>
    /// Build/test verifications running at once (subtasks, repairs and integration together); 0 = no limit. Kept
    /// below <see cref="MaxConcurrency"/>: builds are the heaviest step, workers mostly wait on the model.
    /// </summary>
    public int MaxConcurrentVerifications { get; set; } = 2;

    /// <summary>Keeps prepared verification worktrees ready to reuse.</summary>
    public bool WarmPool { get; set; } = true;

    /// <summary>
    /// Recognized .NET verification commands (only <c>dotnet build</c>/<c>dotnet test</c> chains) restore once per set of
    /// restore inputs and then run with <c>--no-restore</c>; other commands run untouched.
    /// </summary>
    public bool DotnetSharedRestore { get; set; } = true;

    /// <summary>With <see cref="WarmPool"/>: recognized .NET commands build into a per-slot MSBuild ArtifactsPath.</summary>
    public bool DotnetSlotArtifacts { get; set; } = true;

    /// <summary>Runs a fast verification gate before the full one.</summary>
    public bool FastGate { get; set; } = true;

    /// <summary>Prepares the verification worktree while the plan is still being made.</summary>
    public bool PrewarmOnPlan { get; set; } = true;

    /// <summary>Merge driver: null/"" = off; "auto" = look for mergiraf on PATH; otherwise the executable path.</summary>
    public string? Mergiraf { get; set; } = "auto";

    public RepoMemoryOptions Memory { get; set; } = new();

    /// <summary>Workspace (Project) settings for Living Instructions, auto-titles, and file uploads.</summary>
    public WorkspaceOptions Workspaces { get; set; } = new();

    /// <summary>OpenTelemetry export of job, task and repair spans; off unless an OTLP endpoint is set.</summary>
    public TelemetryOptions Telemetry { get; set; } = new();

    /// <summary>Limits MaxConcurrency at startup to what the free RAM supports.</summary>
    public bool AutoConcurrency { get; set; } = true;

    /// <summary>Seconds between recalculations of the limit while running, with AutoConcurrency on; 0 = only at startup.</summary>
    public int ConcurrencyRecheckSeconds { get; set; } = 30;

    /// <summary>RAM (MB) kept free for the system when AutoConcurrency is on.</summary>
    public long ConcurrencyReserveMb { get; set; } = 2048;

    /// <summary>RAM (MB) assumed per concurrent worker when AutoConcurrency is on.</summary>
    public long ConcurrencyPerWorkerMb { get; set; } = 1536;

    /// <summary>Loopback port the server listens on.</summary>
    public int Port { get; set; } = 5317;

    /// <summary>Access from other machines (off by default; see <see cref="RemoteOptions"/>).</summary>
    public RemoteOptions Remote { get; set; } = new();

    /// <summary>Where <c>capataz update</c> publishes from and into (Windows; see <see cref="UpdateOptions"/>).</summary>
    public UpdateOptions Update { get; set; } = new();

    public string CodexExecutable { get; set; } = "codex";

    /// <summary>Runs Codex workers and the quota reading through one warm `codex app-server` process.</summary>
    public bool CodexUseAppServer { get; set; }

    /// <summary>Seconds the Codex app-server process stays alive without use.</summary>
    public int CodexAppServerIdleSeconds { get; set; } = 600;

    /// <summary>
    /// With <see cref="CodexUseAppServer"/>: consecutive Codex runs of the same job in the same worktree (same sandbox
    /// and model) continue one app-server thread, so the provider's prompt cache stays warm. Forgotten when the job ends.
    /// </summary>
    public bool CodexAppServerReuseThreads { get; set; } = true;

    /// <summary>
    /// Price used to estimate the subscription-equivalent cost of Codex workers. Taken from GPT-6.2 Sol (not
    /// confirmed); override it as needed.
    /// </summary>
    public ModelPrice CodexPrice { get; set; } = new()
    {
        CachedInputPerMillion = 0.10m,
        InputPerMillion = 2m,
        OutputPerMillion = 10m,
        PeakMultiplier = 1m,
        PeakWindowsUtc = [],
        PeakDays = [],
    };

    /// <summary>Registers the in-process "fake" worker (for local experiments).</summary>
    public bool EnableFakeWorker { get; set; }

    /// <summary>Hard limit for one subtask (worker run), in seconds.</summary>
    public int SubtaskTimeoutSeconds { get; set; } = 900;

    /// <summary>Question jobs reuse one worktree per repository.</summary>
    public bool ReuseQuestionWorktree { get; set; } = true;

    /// <summary>Maximum size of the earlier conversation given to the workers of a continuation.</summary>
    public int ContextMaxChars { get; set; } = 60000;

    public DshOptions Dsh { get; set; } = new();

    public LeadOptions Lead { get; set; } = new();

    public AdvisorOptions Advisor { get; set; } = new();

    public AdmissionOptions Admission { get; set; } = new();

    public RepairOptions Repair { get; set; } = new();

    public ClaudeWorkerOptions ClaudeWorker { get; set; } = new();

    public BudgetOptions Budget { get; set; } = new();

    /// <summary>Usage icons and user-defined usage meters.</summary>
    public UsageOptions Usage { get; set; } = new();

    public GoldenOptions Golden { get; set; } = new();

    public DependencySyncOptions DependencySync { get; set; } = new();

    public RouterOptions Router { get; set; } = new();

    /// <summary>Per-worker overrides of the catalog defaults.</summary>
    public Dictionary<string, WorkerEntryOptions> Workers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool DirectAnswer { get; set; } = true;

    /// <summary>A request that only asks for pull or push is run by the server itself, on the checked-out branch.</summary>
    public bool GitSync { get; set; } = true;

    public CircuitBreakerOptions CircuitBreaker { get; set; } = new();

    /// <summary>Automatically resumes interrupted jobs after a server restart.</summary>
    public bool AutoResumeInterrupted { get; set; } = false;

    public StuckDetectionOptions StuckDetection { get; set; } = new();

    /// <summary>Trajectory signals of each worker run and the early-escalation rule (off by default: shadow mode).</summary>
    public TrajectoryOptions Trajectory { get; set; } = new();

    public CriticOptions Critic { get; set; } = new();

    public RaceOptions Race { get; set; } = new();

    public DuelOptions Duel { get; set; } = new();

    public ScoutOptions Scout { get; set; } = new();

    public WaveReviewOptions WaveReview { get; set; } = new();

    public ContextRoutingOptions ContextRouting { get; set; } = new();

    public ReproOptions Repro { get; set; } = new();

    public AntigravityOptions Antigravity { get; set; } = new();

    public CopilotOptions Copilot { get; set; } = new();

    public OllamaOptions Ollama { get; set; } = new();

    public GeminiOptions Gemini { get; set; } = new();

    public OpenRouterOptions OpenRouter { get; set; } = new();

    public OpenCodeOptions OpenCode { get; set; } = new();

    public Dictionary<string, AcpWorkerOptions> AcpWorkers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public List<WebhookNotifierOptions> Notifiers { get; set; } = [];

    /// <summary>Seconds a child process gets to exit after an interrupt before it is killed; 0 = kill right away.</summary>
    public int InterruptGraceSeconds { get; set; } = 5;

    /// <summary>Restores existing tests a worker changed or deleted before verifying, and flags skipped or removed assertions.</summary>
    public bool TestGuard { get; set; } = true;

    /// <summary>Other files a worker must not change on its own; flagged like a tampered test (see <see cref="ProtectedFilesOptions"/>).</summary>
    public ProtectedFilesOptions ProtectedFiles { get; set; } = new();

    /// <summary>
    /// Checks, before the lead runs, that the program the job's test and build commands start can be found; a job whose
    /// command cannot run fails at once (failure kind <c>test_command_not_found</c>) instead of paying for work it can never verify.
    /// </summary>
    public bool ValidateCommands { get; set; } = true;

    /// <summary>
    /// After every wave of the plan (subtasks at the same depth of the dependency graph) that has
    /// <c>verifyAlone: false</c> subtasks, merges their branches and runs the build command once on the result, so a
    /// broken combination fails before the next wave starts instead of at integration. The next wave waits for it.
    /// </summary>
    public bool VerifyEachWave { get; set; } = true;

    /// <summary>
    /// Skips per-subtask and per-wave build/verify; runs a single verification at final integration.
    /// </summary>
    public bool VerifyOnlyAtEnd { get; set; } = true;

    /// <summary>
    /// When enabled, applies TestImpact.Narrow on final integration over BaseCommit..commit changed files.
    /// </summary>
    public bool FocusedIntegration { get; set; } = true;

    /// <summary>
    /// If FocusedIntegration is on and the diff filter matches no tests: false = accept clean compile; true = run full suite.
    /// </summary>
    public bool FocusedIntegrationFallbackToFull { get; set; } = false;
}

/// <summary>One MCP server in the <c>McpServers</c> catalog (<c>http</c>/<c>sse</c> remote, or <c>stdio</c> local process).</summary>
public sealed class McpServerConfig
{
    /// <summary>"http", "sse" or "stdio".</summary>
    public string Type { get; set; } = "http";
    public string? Url { get; set; }
    public Dictionary<string, string>? Headers { get; set; }
    public string? Command { get; set; }
    public List<string>? Args { get; set; }
    public Dictionary<string, string>? Env { get; set; }

    /// <summary>Tools that only read and run without asking. Every other tool asks the user first.</summary>
    public List<string>? ReadTools { get; set; }

    /// <summary>Every tool of this server runs without asking. Only for a server that cannot do harm.</summary>
    public bool Trusted { get; set; }
}

/// <summary>One provider in the <c>Providers</c> catalog (unified model providers).</summary>
public sealed class ProviderConfig
{
    /// <summary>Provider type: "gemini", "openrouter", "ollama", "opencode", "claude", "codex", "dsh", "copilot", "antigravity", "custom".</summary>
    public string Type { get; set; } = "gemini";

    /// <summary>Whether this provider is enabled.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Provider-specific configuration (key-value pairs).</summary>
    public Dictionary<string, JsonNode?> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Remote access. With <see cref="Listen"/> set, the server also listens on that address and every request that does
/// not come from loopback must carry the access token (<c>&lt;data&gt;/remote-token</c>) as a Bearer token or cookie.
/// </summary>
public sealed class RemoteOptions
{
    /// <summary>Extra address to listen on, e.g. <c>0.0.0.0:5317</c>, <c>[::]:5317</c> or <c>100.64.0.5:5317</c>. Null/empty = off.</summary>
    public string? Listen { get; set; }

    public bool Enabled => !string.IsNullOrWhiteSpace(Listen);
}

/// <summary>
/// The self-update (<c>capataz update</c>): the checkout whose <c>scripts/Update-Capataz.ps1</c> publishes the new
/// build, and the folder it publishes into. Both are optional; without them the server uses the last target in
/// <c>&lt;data&gt;/update.json</c>, then the repo it was built from, and the default install folder.
/// </summary>
public sealed class UpdateOptions
{
    /// <summary>Checkout with <c>scripts/Update-Capataz.ps1</c>; null/empty = see <see cref="UpdateOptions"/>.</summary>
    public string? Repository { get; set; }

    /// <summary>Installed folder; null/empty = <c>%LOCALAPPDATA%\Programs\Capataz</c>.</summary>
    public string? InstallDirectory { get; set; }
}

public sealed class TelemetryOptions
{
    public OtlpOptions Otlp { get; set; } = new();
}

/// <summary>
/// Where the spans go (a local Jaeger or Tempo, for instance). Without <see cref="Endpoint"/> nothing is exported and no
/// exporter is registered.
/// </summary>
public sealed class OtlpOptions
{
    /// <summary>OTLP endpoint, e.g. <c>http://localhost:4317</c> (grpc) or <c>http://localhost:4318</c> (http). Null/empty = off.</summary>
    public string? Endpoint { get; set; }

    /// <summary><c>grpc</c> (default) or <c>http</c> (http/protobuf; <c>/v1/traces</c> is appended to the endpoint when missing).</summary>
    public string Protocol { get; set; } = "grpc";

    /// <summary>Headers sent with every export, as <c>name=value,name2=value2</c> (an API key for a hosted backend, for example).</summary>
    public string? Headers { get; set; }

    /// <summary>The <c>service.name</c> resource attribute.</summary>
    public string ServiceName { get; set; } = "capataz";
}

/// <summary>
/// A worker's diff that changes these files fails like a tampered test (the subtask or the integration goes to repair).
/// </summary>
public sealed class ProtectedFilesOptions
{
    /// <summary>
    /// CI configuration (<c>.github/workflows/**</c>, <c>.gitlab-ci.yml</c>, <c>.gitlab-ci/**</c>, <c>azure-pipelines*.yml</c>,
    /// <c>.circleci/**</c>, <c>Jenkinsfile</c>), unless the request explicitly mentions CI, workflows or pipelines.
    /// </summary>
    public bool Ci { get; set; } = true;

    /// <summary>
    /// A lockfile (package-lock.json, pnpm-lock.yaml, yarn.lock, packages.lock.json, poetry.lock, Cargo.lock, go.sum)
    /// changed when no manifest of its ecosystem changed in the same diff. Lockfiles written by the dependency sync are exempt.
    /// </summary>
    public bool Lockfiles { get; set; } = true;
}

public sealed class CircuitBreakerOptions
{
    public bool Enabled { get; set; } = true;
    public int FailureThreshold { get; set; } = 3;

    /// <summary>Base of the exponential cooldown.</summary>
    public int CooldownSeconds { get; set; } = 300;

    /// <summary>Ceiling of the cooldown, and the duration for fatal failures.</summary>
    public int FatalCooldownSeconds { get; set; } = 1800;

    public int WindowSeconds { get; set; } = 900;
    public int MinimumRequests { get; set; } = 4;
    public double FailureRateThreshold { get; set; } = 0.5;
    public int HalfOpenSuccessesToClose { get; set; } = 1;
    public int RateLimitDefaultSeconds { get; set; } = 60;

    /// <summary>
    /// How long a worker whose account has no credit stays out (default 6 hours); it doubles each time the account is
    /// found still empty, up to four times this.
    /// </summary>
    public int OutOfCreditCooldownSeconds { get; set; } = 21600;

    /// <summary>Ceiling of the block for an exhausted quota window (default 5 hours).</summary>
    public int QuotaExhaustedMaxSeconds { get; set; } = 18000;

    /// <summary>Ceiling of the block when the reset is explicit (resetsAt, retryAfter, "Resets in"); default 8 days.</summary>
    public int QuotaKnownResetMaxSeconds { get; set; } = 691200;
}

public sealed class StuckDetectionOptions
{
    public bool Enabled { get; set; } = true;
    public int RepeatToolThreshold { get; set; } = 4;
    public int RepeatOutputThreshold { get; set; } = 3;
    public int MaxIdleSeconds { get; set; } = 0;

    /// <summary>0 = off.</summary>
    public int PingPongWindow { get; set; } = 6;
}

/// <summary>
/// Early escalation by trajectory: a run that is not progressing is cancelled before its step limit and goes to the
/// next rung or worker, as a stuck one does. The signals are always recorded (on <c>worker.finished</c>); the rule
/// always runs, in shadow mode while <see cref="EarlyEscalate"/> is off (see <c>capataz stats --trajectory</c>).
/// Thresholds count tool calls. The defaults come from the event history of this project (issue #38).
/// </summary>
public sealed class TrajectoryOptions
{
    /// <summary>Cancel and escalate a run when the rule fires. Off: the rule only records what it would have done.</summary>
    public bool EarlyEscalate { get; set; }

    /// <summary>Tool calls without a file change (from the start or the last change) in a change task; 0 = off.</summary>
    public int MaxCallsWithoutFileChange { get; set; } = 60;

    /// <summary>Times one non-edit call (same tool and target) may be made in a run; 0 = off.</summary>
    public int MaxRepeatedCall { get; set; }

    /// <summary>Times the same tool error may be seen in a run; 0 = off.</summary>
    public int MaxRepeatedError { get; set; }
}

public sealed class CriticOptions
{
    /// <summary>
    /// On by default since 10/12/2026: a hand review of 15 approved jobs found 1 wrong and 4 partial deliveries (tests
    /// green, a stated requirement weakened or missing), which only a review against the request catches.
    /// </summary>
    public bool Enabled { get; set; } = true;
    public string Provider { get; set; } = "codex";
    public string FallbackProvider { get; set; } = "claude";
    public string? Executable { get; set; }
    public string? Model { get; set; }
    public bool AutoRepairBlocking { get; set; } = false;
    public int TimeoutSeconds { get; set; } = 120;
    public int MaxDiffChars { get; set; } = 24000;
}

public sealed class RaceOptions
{
    public int MaxContestants { get; set; } = 3;
    public bool UseCritic { get; set; } = true;

    /// <summary>Diffs whose size differs by up to this fraction count as a tie.</summary>
    public double TieTolerance { get; set; } = 0.2;

    public bool ReproPerCandidate { get; set; } = true;
}

/// <summary>
/// Duel mode: with idle subscription quota (quota that would be lost at the reset), a share of the plain changes runs as a
/// two-way race between the chosen worker and an idle-quota worker of another model family. The arbiter's verdict is
/// recorded as a pairwise comparison (<c>duel.recorded</c>), from which Bradley-Terry scores are fitted and fed to the
/// bandit as a prior. Off by default.
/// </summary>
public sealed class DuelOptions
{
    public bool Enabled { get; set; }

    /// <summary>Share (0..1) of the eligible jobs that become a duel.</summary>
    public double Rate { get; set; } = 0.1;

    /// <summary>Fewer recorded duels than this and the scores are not given to the bandit.</summary>
    public int MinDuels { get; set; } = 20;

    /// <summary>
    /// Weight of the scores in the bandit, in pseudo-observations per arm (0 = never used): a worker with score s counts as
    /// <c>PriorStrength</c> runs of which a share s/(s+1) succeeded, s being relative to the geometric mean of the workers.
    /// </summary>
    public double PriorStrength { get; set; } = 4;

    /// <summary>Virtual games each worker plays, half won, against an average worker (keeps the scores finite).</summary>
    public double Smoothing { get; set; } = 1;
}

public sealed class ScoutOptions
{
    public bool Enabled { get; set; } = false;

    /// <summary>Null = the cheapest read-only worker of the policy.</summary>
    public string? Worker { get; set; } = null;

    public int TimeoutSeconds { get; set; } = 180;
    public int MaxHandoffChars { get; set; } = 4000;
}

public sealed class WaveReviewOptions
{
    public bool Enabled { get; set; } = false;
    public int MinSubtasks { get; set; } = 2;
}

public sealed class ContextRoutingOptions
{
    public bool Enabled { get; set; } = true;
    public double CharsPerToken { get; set; } = 3.5;
    public double SafetyFactor { get; set; } = 1.25;
    public int ReserveTokens { get; set; } = 24000;
    public int PromptOverheadChars { get; set; } = 4000;
}

public sealed class ReproOptions
{
    /// <summary>auto or off.</summary>
    public string Mode { get; set; } = "auto";
    public bool HoldOnCompileError { get; set; } = false;
}

public sealed class AcpWorkerOptions
{
    public bool Enabled { get; set; } = true;
    public string Executable { get; set; } = "";
    public List<string> Arguments { get; set; } = [];
    public Dictionary<string, string> Environment { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int? TimeoutSeconds { get; set; }
    public string? Model { get; set; }

    /// <summary>Keeps the process alive between runs.</summary>
    public bool Pooled { get; set; } = false;
    public int IdleSeconds { get; set; } = 600;
    public int CostRank { get; set; } = 20;
    public bool CheapRepair { get; set; } = true;
    public string? Description { get; set; }

    /// <summary>Seconds an unpooled agent gets to exit after its input is closed, before it is killed.</summary>
    public int CloseGraceSeconds { get; set; } = 2;
}

/// <summary>
/// The GitHub Copilot CLI worker (<c>copilot --acp</c>, see <see cref="Workers.CopilotWorker"/>). Registered only when
/// <see cref="Executable"/> resolves on PATH.
/// </summary>
public sealed class CopilotOptions
{
    public bool Enabled { get; set; } = false;
    public string Executable { get; set; } = "copilot";

    /// <summary>Passed as <c>--model</c>; null leaves the choice to Copilot (its "auto").</summary>
    public string? Model { get; set; }

    public int TimeoutSeconds { get; set; } = 600;

    /// <summary>Per-run cap passed as <c>--max-ai-credits</c> (Copilot's minimum is 30); null = no cap.</summary>
    public int? MaxAiCredits { get; set; }

    /// <summary>Extra arguments after <c>--acp</c>.</summary>
    public List<string> Arguments { get; set; } = [];
}

/// <summary>Local Ollama HTTP endpoint used for low-cost single-turn tasks (router, tie judge, critic fallback, memory).</summary>
public sealed class OllamaOptions
{
    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = "http://127.0.0.1:11434";
    public string Model { get; set; } = "qwen3:8b";
    public string KeepAlive { get; set; } = "5m";
    public int NumCtx { get; set; } = 24576;
    public bool Think { get; set; }
    public int TimeoutSeconds { get; set; } = 30;
}

/// <summary>Free-tier rate limits for a single Gemini model on Google AI Studio.</summary>
public sealed class GeminiFreeLimitOptions
{
    public int RequestsPerMinute { get; set; } = 10;
    public int TokensPerMinute { get; set; } = 250_000;
    public int RequestsPerDay { get; set; } = 250;
}

/// <summary>Google Gemini REST API integration (API key read from environment variable; used for lead, router, critic, tie judge and Google Search grounding).</summary>
public sealed class GeminiOptions
{
    private static readonly (string Prefix, ModelPrice Price)[] KnownPrices =
    [
        ("gemini-3.5-flash-lite", FlatPrice(0.03m, 0.30m, 2.50m)),
        ("gemini-3.8-flash", FlatPrice(0.075m, 0.75m, 3.75m)),
        ("gemini-4-hydrogen", FlatPrice(0.15m, 1.50m, 7.50m)),
        ("gemini-4-neon", FlatPrice(0.25m, 2.50m, 12.50m)),
        ("gemini-4-carbon", FlatPrice(0.40m, 4.00m, 20.00m)),
    ];

    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = "https://generativelanguage.googleapis.com/v1beta";
    public string ApiKeyVariable { get; set; } = "GEMINI_API_KEY";
    public string Model { get; set; } = "gemini-4-hydrogen";
    public string RouterModel { get; set; } = "gemini-3.8-flash";
    public string? CriticModel { get; set; } = "gemini-4-hydrogen";

    /// <summary>Thinking level of router calls ("low", "medium", "high"); empty = the model's default.</summary>
    public string? RouterEffort { get; set; } = "low";

    /// <summary>Thinking level of critic calls; empty = the model's default.</summary>
    public string? CriticEffort { get; set; } = "high";
    public string ResearchModel { get; set; } = "gemini-4-hydrogen";
    public int TimeoutSeconds { get; set; } = 120;

    /// <summary>When true, only models in <see cref="FreeModels"/> are sent to the Gemini REST API — a hard guardrail against accidental billing on AI Studio.</summary>
    public bool FreeTierOnly { get; set; }

    /// <summary>Models served by the AI Studio free tier (prefix-matched, case-insensitive).</summary>
    public List<string> FreeModels { get; set; } =
    [
        "gemini-4-hydrogen",
        "gemini-3.8-flash",
        "gemini-3.6-flash",
        "gemini-3.5-flash-lite",
        "gemma-4"
    ];

    /// <summary>Per-model free-tier limits; models without an entry fall back to <see cref="GeminiFreeLimitOptions"/> defaults.</summary>
    public Dictionary<string, GeminiFreeLimitOptions> FreeLimits { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public ModelPrice Price { get; set; } = FlatPrice(0.15m, 1.50m, 7.50m);

    public Dictionary<string, ModelPrice> ModelPrices { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public ModelPrice ResolvePrice(string? model)
    {
        var name = model?.Trim();
        if (!string.IsNullOrEmpty(name))
        {
            if (ModelPrices.TryGetValue(name, out var exact))
                return exact;
            foreach (var (key, custom) in ModelPrices)
            {
                if (!string.IsNullOrWhiteSpace(key) && name.StartsWith(key.Trim(), StringComparison.OrdinalIgnoreCase))
                    return custom;
            }
            foreach (var (prefix, known) in KnownPrices)
            {
                if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return known;
            }
        }
        return Price;
    }

    private static ModelPrice FlatPrice(decimal cached, decimal input, decimal output) => new()
    {
        CachedInputPerMillion = cached,
        InputPerMillion = input,
        OutputPerMillion = output,
        PeakMultiplier = 1m,
        PeakWindowsUtc = [],
        PeakDays = [],
    };
}

/// <summary>OpenRouter chat API (key read from an environment variable) for single-turn tasks on free models.</summary>
public sealed class OpenRouterOptions
{
    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = "https://openrouter.ai/api/v1";
    public string ApiKeyVariable { get; set; } = "OPENROUTER_API_KEY";

    /// <summary>Tried in order: the next one is used when a model is rate limited or unavailable.</summary>
    public List<string> Models { get; set; } =
    [
        "nvidia/nemotron-3-ultra-550b-a55b:free",
        "google/gemma-4-31b-it:free",
        "nvidia/nemotron-3.5-lightning:free",
        "openrouter/free",
    ];

    public string? RouterModel { get; set; }
    public string? CriticModel { get; set; }
    public int MaxRequestsPerMinute { get; set; } = 20;
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>Daily free-request allowance for the account (1.000 RPD on a free OpenRouter account).</summary>
    public int DailyFreeLimit { get; set; } = 1000;

    /// <summary>When true, sync used/remaining quota from the OpenRouter <c>/key</c> endpoint.</summary>
    public bool SyncKeyEndpoint { get; set; } = false;
}

/// <summary>The OpenCode CLI worker.</summary>
public sealed class OpenCodeOptions
{
    public bool Enabled { get; set; }
    public string Executable { get; set; } = "opencode";

    public List<string> Models { get; set; } =
    [
        "openrouter/nvidia/nemotron-3-ultra-550b-a55b:free",
        "openrouter/google/gemma-4-31b-it:free",
        "openrouter/openrouter/free",
    ];

    public int TimeoutSeconds { get; set; } = 900;

    /// <summary>
    /// Seconds a model may go without any output before the next one of <see cref="Models"/> takes the run; 0 = off.
    /// A free model that hangs would otherwise hold the run for all of <see cref="TimeoutSeconds"/>.
    /// </summary>
    public int IdleTimeoutSeconds { get; set; } = 180;

    public int MaxContextTokens { get; set; } = 128000;
    public List<string> Arguments { get; set; } = [];
}

public sealed class WebhookNotifierOptions
{
    public string Name { get; set; } = "webhook";
    public string Url { get; set; } = "";
    /// <summary>json, discord or slack.</summary>
    public string Format { get; set; } = "json";
    public List<string> Events { get; set; } = ["job.completed", "job.failed", "job.cancelled"];
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int TimeoutSeconds { get; set; } = 10;
}

/// <summary>Everything null = the catalog default.</summary>
public sealed class WorkerEntryOptions
{
    public bool? Enabled { get; set; }
    public string? Description { get; set; }
    public string? Billing { get; set; }
    public bool? Shell { get; set; }
    public bool? Network { get; set; }
    public List<string>? Models { get; set; }
    public List<string>? Efforts { get; set; }
    public int? CostRank { get; set; }
    public string? QuotaSource { get; set; }
    public string? QuotaScope { get; set; }
    public bool? NeedsPlan { get; set; }
    public bool? Direct { get; set; }
    public bool? CheapRepair { get; set; }
    public bool? AnswersInPlace { get; set; }

    /// <summary>Preferred for simple tasks, the last choice for the others (opencode: true).</summary>
    public bool? SimpleOnly { get; set; }
    public string? ModelFamily { get; set; }
    public int? MaxContextTokens { get; set; }
    public CommandWorkerOptions? Command { get; set; }
}

/// <summary>Placeholders in Args: {dir} {model} {effort} {prompt}.</summary>
public sealed class CommandWorkerOptions
{
    public bool Enabled { get; set; } = true;
    public string Executable { get; set; } = "";
    public List<string> Args { get; set; } = [];
    public bool PromptOnStdin { get; set; } = true;

    /// <summary>Fills {model} when the task asks for none (a repair attempt, for instance).</summary>
    public string? Model { get; set; }

    /// <summary>Text placed before every prompt: what this CLI needs to know about its own session.</summary>
    public string? Instructions { get; set; }

    /// <summary>
    /// Regular expression over each output line (stdout and stderr). A match fails the run, whatever the exit code and
    /// the files changed; the group named <c>reason</c> (or the whole match) is the reason. For a CLI that ends its
    /// session quietly when a permission is denied.
    /// </summary>
    public string? FailOnOutput { get; set; }
}

public sealed class RouterOptions
{
    /// <summary>Multidimensional routing (provider, model, effort, action, quota): legacy, shadow or active.</summary>
    public MultidimensionalRoutingOptions Multidimensional { get; set; } = new();

    public bool Enabled { get; set; } = true;
    /// <summary>
    /// Ordered providers the router tries ("claude", "gemini", "openrouter", "ollama", "codex" or "dsh"); the first that
    /// answers wins. Empty = the legacy <see cref="Provider"/> and <see cref="Fallback"/> pair.
    /// </summary>
    public List<string> Providers { get; set; } = [];

    /// <summary><see cref="Providers"/>, or the legacy <see cref="Provider"/> followed by <see cref="Fallback"/>; no blanks or repeats.</summary>
    public IReadOnlyList<string> EffectiveProviders
    {
        get
        {
            IEnumerable<string?> source = Providers.Count > 0 ? Providers : new[] { Provider, Fallback };
            return source
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p!.Trim().ToLowerInvariant())
                .Distinct()
                .ToList();
        }
    }

    /// <summary>Legacy: "claude" (default), "ollama" or "gemini". Prefer <see cref="Providers"/>.</summary>
    public string Provider { get; set; } = "claude";
    public string Executable { get; set; } = "claude";
    public string Model { get; set; } = "haiku";

    /// <summary>
    /// The worker comes from the rule advisor (cheapest eligible, quota, history, thread affinity); the router model only
    /// classifies the request (question, plan, confidence, model and effort of that worker). false = the model also
    /// picks the worker.
    /// </summary>
    public bool WorkerByRules { get; set; } = true;

    /// <summary>
    /// Changes routed to a worker in <see cref="PlanForWorkers"/> always get a plan from the lead (small jobs stay one
    /// subtask). false = the router's own choice.
    /// </summary>
    public bool PlanForCheapWorkers { get; set; } = true;

    /// <summary>The cheap workers for <see cref="PlanForCheapWorkers"/>. Configured values are added to the default.</summary>
    public List<string> PlanForWorkers { get; set; } = ["dsh"];

    /// <summary>
    /// Workers kept for complex tasks: never the automatic first choice, and a fallback, escalation lead or repair only
    /// when the router called the task complex. A worker named by the request still runs. Empty = no reservation.
    /// </summary>
    public List<string> ComplexOnly { get; set; } = [];

    /// <summary>
    /// Share (0 to 1) of the changes <see cref="PlanForCheapWorkers"/> would send to the lead that run directly
    /// instead, drawn at random and recorded in the decision (<c>planTrial</c>), to measure whether the lead pays on
    /// small jobs. A direct job that fails still gets its planned retry. 0 = no trial.
    /// </summary>
    public double PlanTrialRate { get; set; } = 0.5;
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>A worker with this much of its quota used is not a candidate.</summary>
    public double AvoidAtPercent { get; set; } = 90;

    /// <summary>From this much of its quota used, the router is told to prefer another worker.</summary>
    public double WarnAtPercent { get; set; } = 75;

    /// <summary>
    /// <see cref="WarnAtPercent"/> when it is below <see cref="AvoidAtPercent"/>; otherwise 15 points below the avoid
    /// level, so there is always a range in which a worker is only discouraged before it is left out.
    /// </summary>
    /// <summary>
    /// Judge each quota window by its pace: the warn and avoid levels rise with the share of the window already gone,
    /// up to <see cref="PaceCeilingPercent"/> at the reset. false = the fixed levels.
    /// </summary>
    public bool QuotaPacing { get; set; } = true;

    /// <summary>The usage at which a worker is left out right before its window resets.</summary>
    public double PaceCeilingPercent { get; set; } = 95;

    /// <summary>
    /// Real remaining quota (100 − used, not paced) under which a worker is left out whatever the pace credit says: a
    /// window at 92% with two days to go has to last two days, and a run would die half-way when it runs out. 0 = off.
    /// </summary>
    public double MinRemainingPercent { get; set; } = 10;

    /// <summary>
    /// The rule advisor puts a subscription worker whose quota is going unused (well under the pace of every one of its
    /// windows) ahead of the pay-per-use workers.
    /// </summary>
    public bool PreferIdleSubscription { get; set; } = true;

    /// <summary>
    /// The order in which workers are preferred, per kind of task ("simple" and "default"). Workers listed come first, in
    /// that order; the others follow by cost. A configured list replaces the default one; an empty list = the automatic ranking.
    /// </summary>
    public Dictionary<string, List<string>> Order { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["simple"] = ["opencode", "gemini", "codex", "dsh", "copilot", "agy-gemini", "agy-claude", "claude"],
        ["default"] = ["gemini", "codex", "dsh", "copilot", "agy-gemini", "agy-claude", "opencode", "claude"],
    };

    /// <summary>The explicit order for a task: "simple" when <paramref name="simple"/> is true, "default" otherwise; null when none is set.</summary>
    public IReadOnlyList<string>? OrderFor(bool? simple)
    {
        if (Order is null)
            return null;
        var key = simple == true ? "simple" : "default";
        var found = Order.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
        return found.Value is { Count: > 0 } list ? list : null;
    }

    public double EffectiveWarnAtPercent =>
        WarnAtPercent < AvoidAtPercent ? WarnAtPercent : Math.Max(0, AvoidAtPercent - 15);

    public int HistoryDays { get; set; } = 30;

    /// <summary>Fewer runs than this are not shown to the router.</summary>
    public int HistoryMinRuns { get; set; } = 3;

    /// <summary>off, shadow, hybrid, on or bandit.</summary>
    public string Advisor { get; set; } = "hybrid";

    /// <summary>Age at which a past run weighs half in the arm statistics.</summary>
    public double HalfLifeDays { get; set; } = 21;

    public BanditOptions Bandit { get; set; } = new();

    /// <summary>Legacy: optional fallback provider when the primary router is blocked or fails. Prefer <see cref="Providers"/>.</summary>
    public string? Fallback { get; set; }

    /// <summary>Optional executable override for "codex"/"dsh" in <see cref="Providers"/> after the first (defaults to the provider name on PATH).</summary>
    public string? FallbackExecutable { get; set; }
}

public sealed class BanditOptions
{
    public double PriorKappa { get; set; } = 6;
    public double LambdaPerUsd { get; set; } = 1.5;
    public double MuPerSec { get; set; } = 0.0005;
    public double QuotaPenalty { get; set; } = 0.25;
    public double ExploreFloor { get; set; } = 0.05;
    public int Samples { get; set; } = 1000;
    public string PolicyVersion { get; set; } = "bandit-v1";

    /// <summary>
    /// Paces the cost weight to the money budget: once a day <c>λ ← max(LambdaMinPerUsd, λ + PacingEta · (spent − budget) /
    /// budget)</c>, where budget is <c>Budget.MonthlyMoneyUsd</c> over the days of the month and spent is what the paid
    /// workers cost that day. The paced λ starts at <see cref="LambdaPerUsd"/> and is kept in <c>lambda.json</c> in the
    /// data directory. Without a monthly money limit nothing is paced.
    /// </summary>
    public bool Pacing { get; set; }

    /// <summary>Step of the daily pacing of λ.</summary>
    public double PacingEta { get; set; } = 0.5;

    /// <summary>The floor of the paced λ.</summary>
    public double LambdaMinPerUsd { get; set; } = 0.1;

    /// <summary>
    /// Contextual prior from the nearest past tasks (<see cref="Capataz.Core.Stats.KnnPriorIndex"/>): for each arm, the
    /// <see cref="KnnK"/> past runs of that arm on the same kind of task whose prompt is most similar to this one (cosine
    /// of a local hashed TF-IDF embedding, at least <see cref="KnnMinSimilarity"/>) add their similarity as Beta
    /// pseudo-successes or pseudo-failures to the arm's hierarchical posterior, scaled to at most
    /// <see cref="KnnMaxWeight"/> runs in all. Off by default: <c>capataz stats --advisor</c> compares the bandit with and
    /// without it over the history before it is turned on.
    /// </summary>
    public bool KnnPrior { get; set; }

    public int KnnK { get; set; } = 10;

    /// <summary>Cap on the pseudo-counts of one arm, in runs (the hierarchy's own prior weighs <see cref="PriorKappa"/>).</summary>
    public double KnnMaxWeight { get; set; } = 3;

    public double KnnMinSimilarity { get; set; } = 0.2;

    public Capataz.Core.Stats.KnnSettings KnnSettings() => new(KnnK, KnnMaxWeight, KnnMinSimilarity);
}

/// <summary>
/// Workers only edit files, so nobody would update a lockfile after a manifest change. After the worker's commit, for
/// each changed manifest that has the rule's lockfile next to it, the backend runs the rule's command in that folder
/// and commits the result before verification.
/// </summary>
public sealed class DependencySyncOptions
{
    public bool Enabled { get; set; } = true;

    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>Null = <see cref="DefaultRules"/>. Configured rules replace the defaults (they are not appended).</summary>
    public List<DependencySyncRule>? Rules { get; set; }

    public static IReadOnlyList<DependencySyncRule> DefaultRules { get; } =
    [
        new() { Manifest = "package.json", Lockfile = "package-lock.json", Command = "npm install --package-lock-only --ignore-scripts --no-audit --no-fund" },
        new() { Manifest = "package.json", Lockfile = "pnpm-lock.yaml", Command = "pnpm install --lockfile-only --ignore-scripts" },
    ];

    public IReadOnlyList<DependencySyncRule> EffectiveRules => Rules ?? DefaultRules;
}

public sealed class DependencySyncRule
{
    /// <summary>File name of the manifest (matched in any folder).</summary>
    public string Manifest { get; set; } = "";

    /// <summary>The rule applies only when this file exists next to the manifest.</summary>
    public string Lockfile { get; set; } = "";

    /// <summary>Shell command run in the manifest's folder.</summary>
    public string Command { get; set; } = "";
}

public sealed class BudgetOptions
{
    public decimal? MonthlyMoneyUsd { get; set; }
    public int? ClaudeCallsPerDay { get; set; }
    public int? ClaudeCallsPerWeek { get; set; }
    public double WarnFraction { get; set; } = 0.8;
    public string[] MoneyWorkers { get; set; } = ["dsh", "copilot", "gemini"];
    public string[] SubscriptionWorkers { get; set; } = ["codex", "claude"];

    /// <summary>Fraction of a subscription window (0 to 1) after which the worker is treated as exhausted.</summary>
    public double SubscriptionWindowThreshold { get; set; } = 0.95;

    /// <summary>
    /// "off" (default) or "fitted": with "fitted", a Claude run in flight holds the share of the 5h and 7d windows its
    /// tokens are expected to use (token weights fitted by NNLS on <c>worker.finished.quota</c>, see
    /// <c>capataz stats --quota-weights</c>); the budget guard and the router's paced quota count it.
    /// </summary>
    public string QuotaWeights { get; set; } = "off";

    /// <summary>Samples (calls with a quota delta and no concurrent call) below which the token weights are not fitted.</summary>
    public int QuotaWeightsMinSamples { get; set; } = 20;

    public bool QuotaWeightsFitted => string.Equals(QuotaWeights?.Trim(), "fitted", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The golden set (<c>capataz golden</c>): fixed real tasks run now and then to catch quality regressions.</summary>
/// <summary>Settings of the usage display.</summary>
public sealed class UsageOptions
{
    /// <summary>User-defined usage meters, by name.</summary>
    public Dictionary<string, UsageMeterOptions> Meters { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>A user-defined usage meter, read from an HTTP endpoint or a command.</summary>
public sealed class UsageMeterOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>Display name; null uses the dictionary key.</summary>
    public string? Name { get; set; }

    /// <summary>Short label; null uses the first 8 characters of the name.</summary>
    public string? Short { get; set; }

    /// <summary>Icon color as "#rrggbb"; anything else counts as "#8a8f98".</summary>
    public string? Color { get; set; }

    /// <summary>"http" or "command".</summary>
    public string Source { get; set; } = "http";

    /// <summary>Endpoint read when <see cref="Source"/> is "http".</summary>
    public string? Url { get; set; }

    /// <summary>Name of the environment variable that holds the API key.</summary>
    public string? ApiKeyVariable { get; set; }

    /// <summary>Request header that carries the key.</summary>
    public string KeyHeader { get; set; } = "Authorization";

    /// <summary>Text placed before the key in the header value.</summary>
    public string KeyPrefix { get; set; } = "Bearer ";

    /// <summary>JSON path of the used percentage, 0 to 100.</summary>
    public string? UsedPercentPath { get; set; }

    /// <summary>JSON path of the amount used.</summary>
    public string? UsedPath { get; set; }

    /// <summary>JSON path of the limit.</summary>
    public string? LimitPath { get; set; }

    /// <summary>Fixed limit, used when <see cref="LimitPath"/> gives nothing.</summary>
    public decimal? Limit { get; set; }

    /// <summary>JSON path of the remaining amount.</summary>
    public string? RemainingPath { get; set; }

    /// <summary>JSON path of the reset time: ISO 8601, or Unix seconds or milliseconds.</summary>
    public string? ResetsAtPath { get; set; }

    /// <summary>Label of the usage window; null shows "Uso".</summary>
    public string? WindowLabel { get; set; }

    /// <summary>ISO currency code, or "" for a plain number.</summary>
    public string Currency { get; set; } = "";

    /// <summary>Program run when <see cref="Source"/> is "command".</summary>
    public string? Executable { get; set; }

    /// <summary>Arguments passed to <see cref="Executable"/>.</summary>
    public List<string> Arguments { get; set; } = [];

    /// <summary>Seconds between reads; below 60 counts as 60.</summary>
    public int RefreshSeconds { get; set; } = 300;

    /// <summary>Timeout of one read in seconds, clamped to 1..120.</summary>
    public int TimeoutSeconds { get; set; } = 30;
}

public sealed class GoldenOptions
{
    /// <summary>Approval drop (in percentage points, against the previous run) from which <c>golden report</c> alerts.</summary>
    public double AlertDropPoints { get; set; } = 10;
}

public sealed class RepairOptions
{
    public int Rung1Attempts { get; set; } = 1;
    public int Rung2Attempts { get; set; } = 1;
    public int MaxClaudeCalls { get; set; } = 2;
    public string? Rung1Worker { get; set; }
    public bool CrossModelRung1 { get; set; } = true;
    public bool CleanCrossFamilyReset { get; set; } = true;
    public string ClaudeRung1Model { get; set; } = "sonnet";
    public string ClaudeRung1Effort { get; set; } = "low";
    public string ClaudeRung2Model { get; set; } = "opus";
    public string ClaudeRung2Effort { get; set; } = "high";

    /// <summary>
    /// Decide the repair attempts from the recent repairs: a worker that credibly fails after the trigger at hand is not
    /// tried again (rung 1 goes to another worker, rung 2 is skipped), and the cross-model worker is the one with the
    /// lowest cost per working repair instead of the lowest <c>CostRank</c>.
    /// </summary>
    public bool ByCostPerSuccess { get; set; } = true;

    /// <summary>Days of repairs looked at; older ones are forgotten, so a worker left out is tried again in time.</summary>
    public int HistoryDays { get; set; } = 30;

    /// <summary>Repairs of a worker after a trigger needed before it can be left out.</summary>
    public int MinRunsToJudge { get; set; } = 4;

    /// <summary>Half-life, in days, of the weight of a repair in the history.</summary>
    public double HalfLifeDays { get; set; } = 7;

    /// <summary>Days after which a worker that credibly fails is tried again.</summary>
    public double RetestAfterDays { get; set; } = 3;

    /// <summary>
    /// What solving the failure by hand is worth to you, in US$. An attempt whose expected cost per working repair is
    /// above it is not made. 0 = no such limit.
    /// </summary>
    public double HandCostUsd { get; set; }

    /// <summary>
    /// The cost, in US$, of the time a rung-1 attempt wastes when it fails. With <see cref="HandCostUsd"/> and a repair
    /// history, rung 1 is skipped when going straight to the escalation is worth more:
    /// <c>P2·V − C2 &gt; P1·V − C1 + (1 − P1)·(P2·V − C2 − DelayCostUsd)</c>, V being <see cref="HandCostUsd"/>, P the
    /// chances from the history and C the costs per attempt.
    /// </summary>
    public double DelayCostUsd { get; set; } = 0.02;

    /// <summary>
    /// When the repairs of a subtask run out (the escalation failed too), race two workers of different model families
    /// on it, in parallel, and keep the one whose work passes the verification (the smaller diff when both do).
    /// </summary>
    public bool RaceAfterRung2 { get; set; }
    public int JobVerifyTimeoutSeconds { get; set; } = 900;

    /// <summary>
    /// Before any model repairs a failed build or test, run the repository's fix command (<c>fixCommand</c> in
    /// <c>.capataz.json</c>: a formatter, a linter with autofix) and verify again. What it changed is kept only when the
    /// verification then passes.
    /// </summary>
    public bool DeterministicFix { get; set; } = true;

    /// <summary>
    /// Without a <c>fixCommand</c>, a .NET repository (one solution or one project at its root) gets
    /// <c>dotnet format</c> over the C# files the work changed.
    /// </summary>
    public bool AutoDetectFix { get; set; } = true;

    public int FixTimeoutSeconds { get; set; } = 300;
    public int OutputTailLines { get; set; } = 60;

    /// <summary>
    /// In repair of an integration test failure, first run only the failed tests extracted from the previous output;
    /// only run the broader command if they pass.
    /// </summary>
    public bool FailFastRepair { get; set; } = true;
}

public sealed class ClaudeWorkerOptions
{
    public string Executable { get; set; } = "claude";
    public string Model { get; set; } = "sonnet";
    public bool Lean { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 600;
    public string? FallbackModel { get; set; }
    public int? MaxTurns { get; set; }

    /// <summary>
    /// Per-run cost cap passed as <c>--max-budget-usd</c>; null = no cap. A run that reaches it ends like a step limit
    /// (partial work delivered, verification decides), not as an account billing failure.
    /// </summary>
    public decimal? MaxBudgetUsd { get; set; }

    /// <summary>Keeps the start of the prompt stable between runs so the provider cache is reused.</summary>
    public bool StablePrefix { get; set; } = true;
}

public sealed class DshOptions
{
    public string Executable { get; set; } = "dsh";
    public int MaxSteps { get; set; } = 80;
    public ModelPrice Price { get; set; } = new();
    public string? Model { get; set; }
    public Dictionary<string, ModelPrice> ModelPrices { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads the DeepSeek balance before offering or starting dsh; an empty account keeps it out.</summary>
    public bool CheckBalance { get; set; } = true;

    public string BalanceUrl { get; set; } = "https://api.deepseek.com/user/balance";

    /// <summary>Environment variable that holds the key dsh uses; without it the balance is not read.</summary>
    public string ApiKeyVariable { get; set; } = "DEEPSEEK_API_KEY";

    /// <summary>At or below this total the account counts as empty.</summary>
    public decimal MinBalance { get; set; }

    public int BalanceCacheSeconds { get; set; } = 120;
}

/// <summary>
/// Antigravity profiles. Each one runs as an ACP worker over <c>agy acp</c> (see <see cref="Workers.AntigravityAcp"/>).
/// </summary>
public sealed class AntigravityOptions
{
    public string Executable { get; set; } = "agy";
    public int TimeoutSeconds { get; set; } = 600;

    /// <summary>
    /// Keeps one warm <c>agy acp</c> process per profile between runs (see <see cref="AcpWorkerOptions.Pooled"/>). On by
    /// default since the benchmark of issue #40: half the time to first output and a faster median, with no failures.
    /// </summary>
    public bool Pooled { get; set; } = true;

    /// <summary>Seconds a pooled <c>agy acp</c> process stays alive without use.</summary>
    public int IdleSeconds { get; set; } = 600;

    public Dictionary<string, AntigravityProfileOptions> Profiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class AntigravityProfileOptions
{
    public bool Enabled { get; set; } = true;
    public string? Model { get; set; }
    public string? ModelFamily { get; set; }
    public string? QuotaScope { get; set; }
    public string? QuotaSource { get; set; } = "antigravity";
    public string? Description { get; set; }
    public int? CostRank { get; set; }
    public bool? CheapRepair { get; set; }
    public bool? AnswersInPlace { get; set; }

    /// <summary>null = the catalog default.</summary>
    public int? MaxContextTokens { get; set; }
}

public sealed class WorkspaceOptions
{
    /// <summary>After how many completed jobs in the workspace to attempt an instructions refresh (default: 5).</summary>
    public int InstructionsRefreshEveryJobs { get; set; } = 5;

    /// <summary>Minimum hours between instructions refresh attempts (default: 12).</summary>
    public int InstructionsRefreshMinHours { get; set; } = 12;

    /// <summary>Maximum characters for synthesized instructions (default: 6000).</summary>
    public int MaxInstructionsChars { get; set; } = 6000;

    /// <summary>Total character budget for the injected project context block (default: 32000).</summary>
    public int ContextMaxChars { get; set; } = 32_000;

    /// <summary>Maximum characters read from a single context file before it is truncated (default: 12000).</summary>
    public int MaxContextFileChars { get; set; } = 12_000;

    /// <summary>Whether to generate titles for root jobs automatically (default: true).</summary>
    public bool AutoTitleEnabled { get; set; } = true;

    /// <summary>Maximum bytes for a single uploaded file (default: 512 KB).</summary>
    public long MaxUploadedFileBytes { get; set; } = 524288;

    /// <summary>Maximum total bytes for all uploaded files in a workspace (default: 5 MB).</summary>
    public long MaxWorkspaceFilesBytes { get; set; } = 5242880;
}

public sealed class RepoMemoryOptions
{
    public bool Enabled { get; set; } = true;
    public int MaxItems { get; set; } = 5;
    public int TtlDays { get; set; } = 60;

    /// <summary>
    /// Ordered providers that synthesize root-cause repo lessons after a job ends ("ollama" or "openrouter"); the first
    /// whose client is enabled and answers wins, an error tries the next, and the deterministic template is the last
    /// resort. Empty = the legacy <see cref="UseOpenRouter"/> and <see cref="UseOllama"/> flags.
    /// </summary>
    public List<string> Providers { get; set; } = [];

    /// <summary>
    /// <see cref="Providers"/>, or the legacy flags (OpenRouter first, then Ollama); no blanks or repeats.
    /// </summary>
    public IReadOnlyList<string> EffectiveProviders
    {
        get
        {
            IEnumerable<string> source = Providers.Count > 0
                ? Providers
                : (UseOpenRouter ? new[] { "openrouter" } : [])
                    .Concat(UseOllama ? new[] { "ollama" } : []);
            return source
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Trim().ToLowerInvariant())
                .Distinct()
                .ToList();
        }
    }

    /// <summary>Legacy: uses the local Ollama model to synthesize lessons. Prefer <see cref="Providers"/>.</summary>
    public bool UseOllama { get; set; }

    /// <summary>Legacy: same as <see cref="UseOllama"/>, with an OpenRouter model. Prefer <see cref="Providers"/>.</summary>
    public bool UseOpenRouter { get; set; }
}

/// <summary>Price per million tokens in USD, with a multiplier during peak windows.</summary>
public sealed class ModelPrice
{
    public decimal CachedInputPerMillion { get; set; } = 0.003m;
    public decimal InputPerMillion { get; set; } = 0.15m;
    public decimal OutputPerMillion { get; set; } = 0.60m;
    public decimal PeakMultiplier { get; set; } = 2m;

    /// <summary>"HH:mm-HH:mm" windows in UTC.</summary>
    public string[] PeakWindowsUtc { get; set; } = ["01:00-04:00", "06:00-10:00"];

    public DayOfWeek[] PeakDays { get; set; } =
        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday];
}

/// <summary>The wait of a job created with <c>deferrable</c>.</summary>
public sealed class AdmissionOptions
{
    /// <summary>Seconds between two looks at the quotas and at the running jobs.</summary>
    public int PollSeconds { get; set; } = 120;

    /// <summary>A deferred job that waited this long runs as soon as no other job is running. 0 = it waits for idle quota forever.</summary>
    public double MaxWaitHours { get; set; } = 24;
}

/// <summary>The `capataz_ask_advisor` call: a worker asks Claude Opus for advice in one read-only turn.</summary>
public sealed class AdvisorOptions
{
    public bool Enabled { get; set; } = true;
    public string Executable { get; set; } = "claude";
    public string Model { get; set; } = "opus";

    /// <summary>`--max-budget-usd` of one call; null or 0 = no cap.</summary>
    public decimal? MaxBudgetUsd { get; set; } = 0.5m;

    public int MaxTurns { get; set; } = 8;
    public int TimeoutSeconds { get; set; } = 300;
}

public sealed class LeadTier
{
    public string? Model { get; set; }
    public string? Effort { get; set; }
}

public sealed class LeadOptions
{
    public string Executable { get; set; } = "claude";
    public bool Lean { get; set; } = true;
    public string? Model { get; set; } = "sonnet";
    public string? Effort { get; set; } = "low";

    /// <summary>Lead model/effort per task complexity (<see cref="Complexities"/>).</summary>
    public Dictionary<string, LeadTier> ByComplexity { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        [Complexities.Trivial] = new LeadTier { Model = "sonnet", Effort = "low" },
        [Complexities.Simple] = new LeadTier { Model = "sonnet", Effort = "low" },
        [Complexities.Moderate] = new LeadTier { Model = "sonnet", Effort = "medium" },
        [Complexities.Complex] = new LeadTier { Model = "opus", Effort = "high" }
    };

    /// <summary>Model used from the 2nd plan attempt onwards.</summary>
    public string? EscalationModel { get; set; } = "opus";

    /// <summary>0 = no limit.</summary>
    public int MaxTurns { get; set; } = 15;

    /// <summary>
    /// `--max-budget-usd` of one planning call; null or 0 = no cap. Plans cost US$ 0.05 to 0.50 on Sonnet and up to about
    /// twice that on the escalation model, so the default only stops a runaway call.
    /// </summary>
    public decimal? MaxBudgetUsd { get; set; } = 2.00m;

    /// <summary>
    /// When the lead runs out of turns, it is asked once more (per job) to answer from what it already read, without
    /// exploring further.
    /// </summary>
    public bool ReplanOnMaxTurns { get; set; } = true;

    /// <summary>
    /// Reuses the plan of an earlier job with the same request, base commit, workers and lead model instead of calling
    /// the lead again.
    /// </summary>
    public bool ReusePlans { get; set; } = true;

    /// <summary>How far back (days) a plan can be reused from.</summary>
    public int ReusePlanDays { get; set; } = 7;

    /// <summary>
    /// Claude lead only: the stable part of the prompt (rules, format, repository map) is sent once in a persisted
    /// primer session per repository commit and flags, and each planning call forks it (`--resume --fork-session`), so
    /// the prefix is read from the prompt cache instead of written again. The job that creates a primer pays for it.
    /// </summary>
    public bool Primer { get; set; }

    /// <summary>How long (minutes) a primer is reused; keep it under the prompt-cache lifetime (1 h on subscriptions).</summary>
    public int PrimerTtlMinutes { get; set; } = 50;

    /// <summary>"claude", "codex", "dsh" or "gemini".</summary>
    public string Provider { get; set; } = "claude";

    /// <summary>Lead used when the budget refuses the Claude call; null = no fallback.</summary>
    public string? Fallback { get; set; } = "codex";

    /// <summary>
    /// Optional provider used from the 2nd planning attempt onwards (or immediately when <see cref="EscalatePriorFailure"/>
    /// is true and a direct job already failed), e.g. "claude" when <see cref="Provider"/> is "dsh", "codex" or "gemini".
    /// </summary>
    public string? EscalationProvider { get; set; }

    /// <summary>Starts directly on <see cref="EscalationProvider"/> when planning a job that already failed a direct run.</summary>
    public bool EscalatePriorFailure { get; set; } = true;

    public string? CodexModel { get; set; }

    /// <summary>Optional model override for the Gemini lead (defaults to <see cref="GeminiOptions.Model"/>).</summary>
    public string? GeminiModel { get; set; }

    /// <summary>Allows the Gemini lead to invoke Google Search grounding when needed.</summary>
    public bool GeminiGoogleSearch { get; set; } = true;

    /// <summary>
    /// Most seconds one plan waits for free Gemini models (<see cref="GeminiOptions.FreeTierOnly"/>) when there is a
    /// <see cref="Fallback"/>: overloaded, they stay silent for minutes. 0 = <see cref="TimeoutSeconds"/>.
    /// </summary>
    public int GeminiFreeTimeoutSeconds { get; set; } = 60;

    /// <summary>Runs an external web research pre-step via Gemini Google Search when a prompt mentions external APIs/SDKs/versions.</summary>
    public bool WebResearch { get; set; }

    /// <summary>Maximum characters kept from external web research before injecting into the lead prompt.</summary>
    public int WebResearchMaxChars { get; set; } = 4000;

    /// <summary>DeepSeek model of the dsh lead.</summary>
    public string DshModel { get; set; } = "deepseek-v4-pro";

    /// <summary>Price of <see cref="DshModel"/> (defaults: deepseek-v4-pro, off-peak, 24/11/2026).</summary>
    public ModelPrice DshPrice { get; set; } = new() { CachedInputPerMillion = 0.022m, InputPerMillion = 0.66m, OutputPerMillion = 1.98m };
    public bool RepoMap { get; set; } = true;
    public bool RepoMapSymbols { get; set; } = true;

    /// <summary>true = the lead is run with --exclude-dynamic-system-prompt-sections (current behavior).</summary>
    public bool ExcludeDynamicSections { get; set; } = true;
    public string? FallbackModel { get; set; }
    public int RepoMapMaxChars { get; set; } = 12000;

    /// <summary>A classifier decides whether to skip planning when the request does not say.</summary>
    public bool AutoSkipPlan { get; set; } = true;

    /// <summary>
    /// Adds two signals to the plan-skip classifier: the repository is known (at least <see cref="KnownProjectMinJobs"/>
    /// approved jobs in the last <see cref="KnownProjectDays"/> days) and the prompt asks for no new dependency. With
    /// it on, a short single-action change is run without a plan only when both fire as well, and then also when the
    /// cheap-worker rule (<see cref="RouterOptions.PlanForCheapWorkers"/>) would plan it. The signals are recorded on
    /// every routed change either way (<c>decision.planSignals</c>), so the lead trial measures them before this is on.
    /// </summary>
    public bool PlanSkipSignals { get; set; }

    /// <summary>Approved (completed) change jobs a repository needs to count as known.</summary>
    public int KnownProjectMinJobs { get; set; } = 5;

    /// <summary>How far back (days) approved jobs count for a known repository.</summary>
    public int KnownProjectDays { get; set; } = 90;

    /// <summary>
    /// Worker of a read-only exploration run before the lead of a planned job (e.g. "codex", on its subscription): it
    /// names the relevant files, entry points, test commands and risks, and the lead plans from that handoff. Null = off.
    /// </summary>
    public string? Explorer { get; set; }

    /// <summary>
    /// Share (0 to 1) of the planned jobs that run <see cref="Explorer"/>, drawn at random and recorded on the job
    /// (<c>explorerTrial</c>, with its propensity) so `capataz stats --advisor` compares lead cost, turns and approval
    /// with and without it. 1 = always (no trial); 0 = never.
    /// </summary>
    public double ExplorerTrialRate { get; set; } = 1;

    public int ExplorerTimeoutSeconds { get; set; } = 240;

    /// <summary>Longest explorer handoff put into the lead prompt.</summary>
    public int ExplorerMaxHandoffChars { get; set; } = 4000;

    /// <summary>
    /// When <see cref="Explorer"/> produces a handoff, runs the 1st lead attempt without tools (<c>--tools ""</c>) using
    /// the handoff and relevant file excerpts; falls back to tools on the 2nd attempt if planning fails.
    /// </summary>
    public bool ExplorerSingleShot { get; set; } = true;

    /// <summary>Maximum characters of file excerpts read from the explorer's file list for single-shot planning.</summary>
    public int ExplorerMaxContextChars { get; set; } = 40000;

    public bool EscalateSkipPlanFailures { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>Keeps the start of the lead prompt stable between runs so the provider cache is reused.</summary>
    public bool StablePrefix { get; set; } = true;

    /// <summary>
    /// Reads the plan while the Claude lead writes it (<c>--include-partial-messages</c>) and starts each root subtask
    /// (no dependsOn, valid on its own, sharing no file with an earlier subtask) as soon as it is complete, once the plan
    /// has said it is not atomic and has more than one subtask. The final plan keeps an early subtask that it has
    /// unchanged and still a root; any other is cancelled and its branch deleted (<c>plan.early_discarded</c>).
    /// Not for questions or plans to approve. Off by default.
    /// </summary>
    public bool StreamPlan { get; set; }
}

/// <summary>Layout of the data directory, which always lives outside the target repository.</summary>
public sealed class DataPaths
{
    public DataPaths(string root)
    {
        Directory.CreateDirectory(root);
        // Workers get paths under Root, so it must be the real (non-redirected) location.
        Root = Processes.RealPath.Resolve(root);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(WorktreesDirectory);
        Directory.CreateDirectory(VerifyDirectory);
    }

    public string Root { get; }
    public string DatabasePath => Path.Combine(Root, "capataz.db");
    public string LogsDirectory => Path.Combine(Root, "logs");
    public string WorktreesDirectory => Path.Combine(Root, "worktrees");
    public string VerifyDirectory => Path.Combine(Root, "verify");

    /// <summary>The OpenCode worker's own session database, apart from the user's.</summary>
    public string OpenCodeDatabase => Path.Combine(Root, "opencode", "opencode.db");

    public string WorkerLog(string taskId) => Path.Combine(LogsDirectory, $"{taskId}.jsonl");
    public string WorkerStderrLog(string taskId) => Path.Combine(LogsDirectory, $"{taskId}.stderr.log");
    /// <summary>The tool calls of a job (the key is the job id, or the task id for a task without a job).</summary>
    public string ActivityLog(string jobId) => Path.Combine(LogsDirectory, $"{jobId}.activity.jsonl");
    public string TaskWorktree(string taskId) => Path.Combine(WorktreesDirectory, taskId);
    public string VerifyWorktree(string taskId) => Path.Combine(VerifyDirectory, taskId);

    /// <summary>Reusable worktree of question jobs, one per repository.</summary>
    public string QuestionWorktree(string repoPath)
    {
        var key = Processes.RealPath.Resolve(repoPath).ToLowerInvariant();
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(key));
        return Path.Combine(Root, "qworktrees", Convert.ToHexStringLower(hash)[..12]);
    }

    public static string DefaultRoot()
    {
        // LocalApplicationData is %LOCALAPPDATA% on Windows and $XDG_DATA_HOME or ~/.local/share on Linux.
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
        return Path.Combine(baseDir, OperatingSystem.IsWindows() ? "Capataz" : "capataz");
    }
}

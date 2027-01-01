using System.Text.Json.Nodes;

namespace Capataz.Core;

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

    /// <summary>Which providers the content of each repository may go to.</summary>
    public PrivacyOptions Privacy { get; set; } = new();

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
    public long ConcurrencyPerWorkerMb { get; set; } = 768;

    /// <summary>Loopback port the server listens on.</summary>
    public int Port { get; set; } = 5317;

    /// <summary>Access from other machines (off by default; see <see cref="RemoteOptions"/>).</summary>
    public RemoteOptions Remote { get; set; } = new();

    /// <summary>Usage data of several installations in one (off by default; see <see cref="FleetOptions"/>).</summary>
    public FleetOptions Fleet { get; set; } = new();

    /// <summary>Where <c>capataz update</c> publishes from and into (Windows; see <see cref="UpdateOptions"/>).</summary>
    public UpdateOptions Update { get; set; } = new();

    /// <summary>Periodic backups of the data directory.</summary>
    public BackupOptions Backup { get; set; } = new();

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

    /// <summary>Time limit for read-only question runs so simple questions cannot linger for 15 minutes.</summary>
    public int QuestionTimeoutSeconds { get; set; } = 180;

    /// <summary>Question jobs reuse one worktree per repository.</summary>
    public bool ReuseQuestionWorktree { get; set; } = true;

    /// <summary>Maximum size of the earlier conversation given to the workers of a continuation.</summary>
    public int ContextMaxChars { get; set; } = 60000;

    public DshOptions Dsh { get; set; } = new();

    public LeadOptions Lead { get; set; } = new();

    public AdvisorOptions Advisor { get; set; } = new();

    /// <summary>Questions of running workers (see <see cref="WorkerQuestionOptions"/>).</summary>
    public WorkerQuestionOptions WorkerQuestions { get; set; } = new();

    public AdmissionOptions Admission { get; set; } = new();

    public RepairOptions Repair { get; set; } = new();

    public ClaudeWorkerOptions ClaudeWorker { get; set; } = new();

    public Budget.FreeCallOptions FreeCalls { get; set; } = new();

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

    /// <summary>The review of what a delivery looks like (see <see cref="VisualCriticOptions"/>).</summary>
    public VisualCriticOptions VisualCritic { get; set; } = new();

    /// <summary>The review of the text a delivery is made of (see <see cref="TextCriticOptions"/>).</summary>
    public TextCriticOptions TextCritic { get; set; } = new();

    /// <summary>The files jobs keep (see <see cref="ArtifactOptions"/>).</summary>
    public ArtifactOptions Artifacts { get; set; } = new();

    /// <summary>The verification stages of jobs that do not deliver code (see <see cref="CheckOptions"/>).</summary>
    public CheckOptions Checks { get; set; } = new();

    /// <summary>Jobs on folders without git (see <see cref="PlainFolderOptions"/>).</summary>
    public PlainFolderOptions PlainFolders { get; set; } = new();
    public KindSetOptions Kinds { get; set; } = new();

    /// <summary>The media tools and limits used to inspect rendered files (see <see cref="MediaOptions"/>).</summary>
    public MediaOptions Media { get; set; } = new();

    /// <summary>Runs the critic and the repro check alongside the integration verification instead of after it.</summary>
    public bool SpeculativeReview { get; set; } = true;

    /// <summary>Files put into a subtask's prompt (see <see cref="ContextPacketOptions"/>).</summary>
    public ContextPacketOptions ContextPacket { get; set; } = new();

    /// <summary>Second model call for slow answers (see <see cref="HedgeOptions"/>).</summary>
    public HedgeOptions Hedge { get; set; } = new();

    /// <summary>Jobs split in several subtasks (see <see cref="SwarmOptions"/>).</summary>
    public SwarmOptions Swarm { get; set; } = new();

    /// <summary>What a job knows of the other sessions of its project (see <see cref="SessionOptions"/>).</summary>
    public SessionOptions Sessions { get; set; } = new();

    /// <summary>Named team profiles and tool policies by role.</summary>
    public TeamOptions Team { get; set; } = new();

    public RaceOptions Race { get; set; } = new();

    public DuelOptions Duel { get; set; } = new();

    public ScoutOptions Scout { get; set; } = new();

    public WaveReviewOptions WaveReview { get; set; } = new();

    public ContextRoutingOptions ContextRouting { get; set; } = new();

    public ReproOptions Repro { get; set; } = new();

    public TestStrengthOptions TestStrength { get; set; } = new();

    public AntigravityOptions Antigravity { get; set; } = new();

    public CopilotOptions Copilot { get; set; } = new();

    public ModelCatalogDiscoveryOptions ModelCatalogDiscovery { get; set; } = new();

    public OllamaOptions Ollama { get; set; } = new();

    public GeminiOptions Gemini { get; set; } = new();

    public OpenRouterOptions OpenRouter { get; set; } = new();

    public AnthropicOptions Anthropic { get; set; } = new();

    /// <summary>Providers with the OpenAI chat API by name; the presets are off until <c>Enabled</c> is set.</summary>
    public Dictionary<string, OpenAiCompatibleOptions> OpenAiCompatible { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cerebras"] = new()
        {
            BaseUrl = "https://api.cerebras.ai/v1",
            ApiKeyVariable = "CEREBRAS_API_KEY",
            Models = ["gpt-oss-120b"],
            MaxRequestsPerMinute = 30,
            MaxContextTokens = 8192,
        },
        ["groq"] = new()
        {
            BaseUrl = "https://api.groq.com/openai/v1",
            ApiKeyVariable = "GROQ_API_KEY",
            Models = ["openai/gpt-oss-20b"],
            MaxRequestsPerMinute = 10,
            DailyRequestLimit = 100,
        },
        ["nvidia"] = new()
        {
            BaseUrl = "https://integrate.api.nvidia.com/v1",
            ApiKeyVariable = "NVIDIA_API_KEY",
            Models = ["nvidia/nemotron-3.5-lightning-30b-a3b"],
            MaxRequestsPerMinute = 40,
            DailyRequestLimit = 10_000,
            // The API reference of this model does not list json_schema.
            SchemaMode = "json_object",
        },
    };

    /// <summary>The options of a provider named in <see cref="OpenAiCompatible"/>, only when it is enabled.</summary>
    public OpenAiCompatibleOptions? CompatibleProvider(string? name) =>
        !string.IsNullOrWhiteSpace(name) && OpenAiCompatible.TryGetValue(name.Trim(), out var o) && o.Enabled ? o : null;

    public OpenCodeOptions OpenCode { get; set; } = new();

    public FreeHttpOptions FreeHttp { get; set; } = new();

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

    /// <summary>The guide and skills of a repository (see <see cref="RepoStandardsOptions"/>).</summary>
    public RepoStandardsOptions RepoStandards { get; set; } = new();

    /// <summary>Commands a repository runs at points of a job (see <see cref="HookOptions"/>).</summary>
    public HookOptions Hooks { get; set; } = new();

    /// <summary>Pull requests and issues followed on GitHub (see <see cref="GitHubLoopOptions"/>).</summary>
    public GitHubLoopOptions GitHubLoop { get; set; } = new();

    /// <summary>Checks of delivered pages in a browser (see <see cref="BrowserCheckOptions"/>).</summary>
    public BrowserCheckOptions BrowserChecks { get; set; } = new();

    /// <summary>Restriction of the worker processes (see <see cref="SandboxOptions"/>).</summary>
    public SandboxOptions Sandbox { get; set; } = new();

    /// <summary>The Agent2Agent protocol (see <see cref="A2aOptions"/>).</summary>
    public A2aOptions A2A { get; set; } = new();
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

/// <summary>Options for model catalog discovery (how models are discovered from providers).</summary>
public sealed class ModelCatalogDiscoveryOptions
{
    /// <summary>Enable/disable automatic model catalog discovery.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Cache duration in minutes for discovered models.</summary>
    public int CacheDurationMinutes { get; set; } = 30;

    /// <summary>Whether to include OpenRouter models in discovery.</summary>
    public bool IncludeOpenRouter { get; set; } = true;

    /// <summary>Whether to include Gemini models in discovery.</summary>
    public bool IncludeGemini { get; set; } = true;

    /// <summary>Whether to include Ollama models in discovery.</summary>
    public bool IncludeOllama { get; set; } = true;

    /// <summary>Whether to include OpenCode CLI models in discovery.</summary>
    public bool IncludeOpenCode { get; set; } = true;

    /// <summary>Maximum number of models to return per provider.</summary>
    public int MaxModelsPerProvider { get; set; } = 100;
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

    /// <summary>Release channel the update check follows: <c>stable</c> (no pre-releases) or <c>beta</c> (all).</summary>
    public string Channel { get; set; } = DefaultChannelFor(InstalledVersion());

    /// <summary>The default channel for a version: <c>beta</c> when it is a pre-release (has a <c>-</c>), else <c>stable</c>.</summary>
    public static string DefaultChannelFor(string version) =>
        version.Split('+')[0].Contains('-') ? "beta" : "stable";

    private static string InstalledVersion()
    {
        var asm = typeof(UpdateOptions).Assembly;
        return asm.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                   .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
               ?? asm.GetName().Version?.ToString() ?? "0.0.0";
    }

    /// <summary>Whether the server looks for a newer release (it never applies one by itself).</summary>
    public bool Check { get; set; } = true;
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

    /// <summary>Maximum bytes for a single uploaded binary file (default: 25 MB).</summary>
    public long MaxUploadedBinaryBytes { get; set; } = 26214400;

    /// <summary>Maximum total bytes for all binary files in a workspace (default: 250 MB).</summary>
    public long MaxWorkspaceBinaryBytes { get; set; } = 262144000;
}

public sealed class RepoMemoryOptions
{
    public bool Enabled { get; set; } = true;
    public int MaxItems { get; set; } = 3;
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

    /// <summary>Maximum characters of memory put into one prompt.</summary>
    public int MaxChars { get; set; } = 2000;

    /// <summary>Percentage of jobs left without memory, to measure what it is worth; 0 = none.</summary>
    public int HoldoutPercent { get; set; }

    /// <summary>Repositories whose lessons may only be synthesized by the local model ("ollama").</summary>
    public List<string> LocalOnlyRepos { get; set; } = [];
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

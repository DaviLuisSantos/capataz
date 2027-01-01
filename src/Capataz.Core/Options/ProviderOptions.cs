namespace Capataz.Core;

public sealed class AcpWorkerOptions
{
    public bool Enabled { get; set; } = true;
    public string Executable { get; set; } = "";
    public List<string> Arguments { get; set; } = [];
    public Dictionary<string, string> Environment { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Provider keys this agent may inherit from the server's environment.</summary>
    public List<string> KeepVariables { get; set; } = [];
    public int? TimeoutSeconds { get; set; }

    /// <summary>
    /// Seconds the agent may go without sending anything before it is stopped; 0 = no limit. A run that had not started to work gets
    /// one more try on a new process. A command the agent runs in silence counts, so leave room for the longest one.
    /// </summary>
    public int SilenceTimeoutSeconds { get; set; }
    public string? Model { get; set; }

    /// <summary>The model takes images with the prompt, so the agent can be the visual critic.</summary>
    public bool Vision { get; set; }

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

    /// <summary>Seconds a call waits for the first token before trying something else.</summary>
    public int FirstTokenTimeoutSeconds { get; set; } = 15;

    /// <summary>Modelo do worker numa conversa (chat) sem modelo pedido; vazio = o mesmo de Model.</summary>
    public string? ChatModel { get; set; } = "gemini-3.5-flash-lite";

    /// <summary>Quando um modelo falha por motivo que não é da conta, o worker tenta o próximo da lista.</summary>
    public bool ModelRotation { get; set; } = true;

    /// <summary>Modelos da rotação, em ordem; vazio = FreeModels (sem os gemma).</summary>
    public List<string> RotationModels { get; set; } = [];

    /// <summary>Segundos que uma chamada em streaming espera pela primeira resposta quando há outro modelo para tentar.</summary>
    public int FirstAnswerSeconds { get; set; } = 45;

    /// <summary>HTTP requests per worker run, including retries; zero means unlimited.</summary>
    public int MaxApiRequestsPerRun { get; set; } = 0;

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

    /// <summary>Models that accept images; a call with images only goes to one of these. Empty = no images on this provider.</summary>
    public List<string> VisionModels { get; set; } = [];

    public int MaxRequestsPerMinute { get; set; } = 20;
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>Seconds a call waits for the first token before trying something else.</summary>
    public int FirstTokenTimeoutSeconds { get; set; } = 15;

    /// <summary>Seconds a free model called by a CLI may stay silent in the middle of its answer; 0 = no limit.</summary>
    public int SseInterTokenTimeoutSeconds { get; set; } = 18;

    /// <summary>The same before its first token, which waits in a queue; 0 = the limit above.</summary>
    public int SseFirstTokenTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Free models OpenRouter itself may use when the one a CLI asked for does not answer (at most two are sent). Empty = none.
    /// </summary>
    public List<string> FallbackModels { get; set; } = [];

    /// <summary>Daily free-request allowance for the account (1.000 RPD on a free OpenRouter account).</summary>
    public int DailyFreeLimit { get; set; } = 50;

    /// <summary>When true, sync used/remaining quota from the OpenRouter <c>/key</c> endpoint.</summary>
    public bool SyncKeyEndpoint { get; set; } = false;
}

/// <summary>A provider with the OpenAI <c>chat/completions</c> API, named in <see cref="CapatazOptions.OpenAiCompatible"/>.</summary>
public sealed class OpenAiCompatibleOptions
{
    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = "";
    public string ApiKeyVariable { get; set; } = "";

    /// <summary>Tried in order: the next one is used when a model is rate limited or unavailable.</summary>
    public List<string> Models { get; set; } = [];

    /// <summary>Null = the first of <see cref="Models"/>.</summary>
    public string? RouterModel { get; set; }

    /// <summary>Models that accept images; a call with images only goes to one of these. Empty = no images on this provider.</summary>
    public List<string> VisionModels { get; set; } = [];

    public int MaxRequestsPerMinute { get; set; } = 30;

    /// <summary>Requests a day (UTC) this provider accepts; no request is sent past it. Null = no known daily limit.</summary>
    public int? DailyRequestLimit { get; set; }
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>An estimated prompt (chars / 4) above this is not sent; null = no limit.</summary>
    public int? MaxContextTokens { get; set; }

    /// <summary><c>json_schema</c> (strict) or <c>json_object</c> (the schema goes in the prompt).</summary>
    public string SchemaMode { get; set; } = "json_schema";
}

/// <summary>
/// The worker that calls free models over HTTP inside Capataz, without a CLI (<c>free-http</c>): an alternative to
/// <see cref="OpenCodeOptions"/>, off until enabled.
/// </summary>
public sealed class FreeHttpOptions
{
    public bool Enabled { get; set; }

    /// <summary>
    /// Tried in order, each as <c>provider/model</c>: <c>openrouter</c> or a name of
    /// <see cref="CapatazOptions.OpenAiCompatible"/>. The provider must be enabled and have its key; of OpenRouter, only free models.
    /// </summary>
    public List<string> Models { get; set; } =
    [
        "openrouter/nvidia/nemotron-3-ultra-550b-a55b:free",
        "openrouter/google/gemma-4-31b-it:free",
        "openrouter/openrouter/free",
    ];

    public int TimeoutSeconds { get; set; } = 900;

    /// <summary>Answers a run may ask of the models; at the limit its changes are kept and the verification decides.</summary>
    public int MaxTurns { get; set; } = 50;

    /// <summary>Seconds a model may take to start its answer before the next one is tried; 0 = the limit below.</summary>
    public int FirstTokenTimeoutSeconds { get; set; } = 30;

    /// <summary>Seconds a model may stay silent in the middle of its answer before the next one is tried; 0 = no limit.</summary>
    public int InterTokenTimeoutSeconds { get; set; } = 15;

    public int MaxContextTokens { get; set; } = 128_000;

    /// <summary>
    /// <c>compact-anchored</c>: edits by line anchors, compiles after each round of edits and asks to fix what does not compile;
    /// <c>frontier</c>: edits by exact text and compiles only when the model asks.
    /// </summary>
    public string HarnessProfile { get; set; } = HarnessProfiles.CompactAnchored;

    /// <summary>Model families (openai, google, qwen...) that get <c>frontier</c> whatever <see cref="HarnessProfile"/> says.</summary>
    public List<string> FrontierFamilies { get; set; } = [];
}

/// <summary>How much help the tools of <see cref="FreeHttpOptions"/> give the model.</summary>
public static class HarnessProfiles
{
    public const string Frontier = "frontier";
    public const string CompactAnchored = "compact-anchored";

    /// <summary>The profile of a model by its family; an unknown value is the default one.</summary>
    public static bool IsAnchored(FreeHttpOptions options, string? family) =>
        !string.Equals(options.HarnessProfile?.Trim(), Frontier, StringComparison.OrdinalIgnoreCase)
        && !(family is not null && options.FrontierFamilies.Contains(family, StringComparer.OrdinalIgnoreCase));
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

    /// <summary>
    /// Seconds a model may take to send its first event before the next one of <see cref="Models"/> takes the run;
    /// 0 = IdleTimeoutSeconds applies. After the first event, IdleTimeoutSeconds is the limit.
    /// </summary>
    public int FirstOutputTimeoutSeconds { get; set; } = 30;

    public int MaxContextTokens { get; set; } = 128000;
    public List<string> Arguments { get; set; } = [];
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

    /// <summary>Provider keys this CLI may inherit from the server's environment.</summary>
    public List<string> KeepVariables { get; set; } = [];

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

/// <summary>
/// The Anthropic API, billed per token to a key of its own; apart from the <c>claude</c> provider, which is the
/// subscription. Off by default and never a reserve by itself: it works only where it is chosen.
/// </summary>
public sealed class AnthropicOptions
{
    public const string ProviderName = "anthropic";

    /// <summary>Lets the Anthropic API be used where it is chosen.</summary>
    public bool Enabled { get; set; }

    /// <summary>Environment variable the API key is read from.</summary>
    public string ApiKeyVariable { get; set; } = "CAPATAZ_ANTHROPIC_API_KEY";

    /// <summary>What the key may spend per month (UTC), in US$; no call starts past it. Empty = no limit.</summary>
    public decimal? MonthlyLimitUsd { get; set; } = 10m;

    /// <summary>What one code run may spend, in US$; the run ends when it gets there. Empty = up to the monthly limit.</summary>
    public decimal? MaxRunUsd { get; set; } = 2m;

    /// <summary>The main model: the strong tier, and the only one when <see cref="AutoSelectModel"/> is off.</summary>
    public string Model { get; set; } = "claude-opus-5-6";

    /// <summary>Picks the model by the task (see <see cref="Routing.ModelTiers"/>); false = always <see cref="Model"/>.</summary>
    public bool AutoSelectModel { get; set; } = true;

    /// <summary>Model of the fast tier; empty = the main one. <see cref="TextModel"/> takes its place when set.</summary>
    public string FastModel { get; set; } = "claude-haiku-5-5";

    /// <summary>Model of the balanced tier; empty = the main one.</summary>
    public string BalancedModel { get; set; } = "claude-sonnet-5-6";

    /// <summary>
    /// Model for the short text calls (router, titles, memory, instructions) and the fast tier; empty =
    /// <see cref="FastModel"/> for both, or the main model for the text calls when <see cref="AutoSelectModel"/> is off.
    /// </summary>
    public string TextModel { get; set; } = "";

    /// <summary>The model of the fast tier.</summary>
    public string EffectiveFastModel() =>
        !string.IsNullOrWhiteSpace(TextModel) ? TextModel.Trim()
        : !string.IsNullOrWhiteSpace(FastModel) ? FastModel.Trim()
        : Model;

    /// <summary>The model of the balanced tier.</summary>
    public string EffectiveBalancedModel() => string.IsNullOrWhiteSpace(BalancedModel) ? Model : BalancedModel.Trim();

    /// <summary>The model of the strong tier.</summary>
    public string EffectiveStrongModel() => Model;

    /// <summary>The model of the short text calls.</summary>
    public string EffectiveTextModel() =>
        !string.IsNullOrWhiteSpace(TextModel) ? TextModel.Trim()
        : AutoSelectModel ? EffectiveFastModel()
        : Model;
}

public sealed class ClaudeWorkerOptions
{
    public string Executable { get; set; } = "claude";
    public string Model { get; set; } = "sonnet";

    /// <summary>Model of a chat that asks for none; empty = <see cref="Model"/>.</summary>
    public string? ChatModel { get; set; } = "haiku";

    /// <summary>Effort of a chat that asks for none; empty = the default of the CLI.</summary>
    public string? ChatEffort { get; set; } = "low";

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

    /// <summary>Lets a run keep its session so a follow-up message can resume it instead of starting over.</summary>
    public bool ResumeSessions { get; set; } = true;

    /// <summary>
    /// Keeps the process of a chat conversation alive between its messages, so the next one skips the start of the CLI
    /// and of its MCP servers. Needs <see cref="ResumeSessions"/>.
    /// </summary>
    public bool LiveSessions { get; set; } = true;

    /// <summary>How long a live conversation process waits for the next message before it is closed.</summary>
    public int LiveIdleSeconds { get; set; } = 600;

    /// <summary>Allows the Claude CLI to use its built-in WebSearch tool on read-only chat or question runs when requested.</summary>
    public bool AllowWebSearch { get; set; } = false;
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

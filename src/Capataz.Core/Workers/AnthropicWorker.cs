using System.Text.Json;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>
/// The Claude Code CLI of <see cref="ClaudeWorker"/>, billed to the Anthropic API key instead of the subscription: only
/// this process gets the key. Each run is capped by <see cref="AnthropicOptions.MaxRunUsd"/> and by what is left of the
/// monthly limit.
/// </summary>
public sealed class AnthropicWorker(
    AnthropicOptions options, ClaudeWorkerOptions cli, AnthropicSpend spend, TimeProvider time, Func<string, string?> env)
    : IWorker, IExecutableWorker, IWorkerDefaults, IChatModelDefault, ISessionWorker, IResumableWorker
{
    // Its own: a session of the subscription is never continued with the key. No process stays alive between runs, since
    // the cost cap belongs to one run.
    private readonly ClaudeLiveSessions _sessions = new(time);

    public string Name => AnthropicOptions.ProviderName;

    public string Executable => cli.Executable;

    public string? DefaultModel => BaseModel;

    public string? DefaultChatModel => BaseModel;

    /// <summary>The model of a run that asks for none: the balanced tier, or the main model without the automatic choice.</summary>
    private string BaseModel => options.AutoSelectModel ? options.EffectiveBalancedModel() : options.Model;

    public string? DefaultEffort => null;

    public bool ResumesSessions => cli.ResumeSessions;

    public bool CanResume(WorkerSettings? settings) =>
        cli.ResumeSessions && settings is { KeepSession: true, ChatMode: false };

    public void ForgetSession(string sessionId) => _sessions.Forget(sessionId);

    public async Task<WorkerResult> RunAsync(
        string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
        CancellationToken cancellationToken, WorkerSettings? settings = null)
    {
        if (!options.Enabled)
            return Refused("the Anthropic API is switched off");
        if (WorkerValues.Clean(env(options.ApiKeyVariable)) is not { } key)
            return Refused($"the Anthropic API has no key ({options.ApiKeyVariable})");
        // Without a cap of its own, the run holds all that is left; with no limit either, nothing is held.
        var most = options.MaxRunUsd is > 0 and { } cap ? cap : spend.LimitUsd ?? 0m;
        using var room = spend.Reserve(most, partial: true, out var refusal);
        if (room is null)
            return Refused(refusal!);

        var baseModel = BaseModel;
        var worker = new ClaudeWorker(new ClaudeWorkerOptions
        {
            Executable = cli.Executable,
            Model = baseModel,
            // The key keeps the model of its own options in a chat too.
            ChatModel = null,
            ChatEffort = null,
            Lean = cli.Lean,
            TimeoutSeconds = cli.TimeoutSeconds,
            MaxTurns = cli.MaxTurns,
            MaxBudgetUsd = room.HeldUsd > 0 ? room.HeldUsd : null,
            StablePrefix = cli.StablePrefix,
            ResumeSessions = cli.ResumeSessions,
            LiveSessions = false,
        }, telemetry: null!, _sessions) { ApiKey = key };

        var meter = new RunMeter(WorkerValues.Clean(settings?.Model) ?? baseModel);
        decimal? cost = null;
        try
        {
            var result = await worker.RunAsync(workingDirectory, prompt, timeLimit, line =>
            {
                if (line.Stream == OutputStream.StdOut)
                    meter.Read(line.Text);
                return onProgress(line);
            }, cancellationToken, settings).ConfigureAwait(false);
            // A run that was cut off reports no cost: what its messages used is what there is.
            cost = result.EstimatedCostUsd ?? meter.CostUsd;
            return result with
            {
                EstimatedCostUsd = cost,
                FailureReason = result.FailureReason == WorkerFailures.ClaudeLoginExpired || SaysBadKey(result)
                    ? "the Anthropic API refused the key: check it in Settings > Providers"
                    : result.FailureReason,
            };
        }
        finally
        {
            room.Settle(cost ?? meter.CostUsd);
        }
    }

    /// <summary>The CLI's "Invalid API key · Fix external API key".</summary>
    private static bool SaysBadKey(WorkerResult result) =>
        result.ExitCode != 0 && (result.FailureReason ?? result.FinalMessage)?.Contains("invalid api key", StringComparison.OrdinalIgnoreCase) == true;

    private static WorkerResult Refused(string reason) =>
        new(1, null, null, false, false, TimeSpan.Zero, 0m, FailureReason: reason);

    /// <summary>The cost of a run by the usage of each message in the CLI's <c>stream-json</c> output.</summary>
    public sealed class RunMeter(string model)
    {
        private readonly Dictionary<string, (string Model, TokenUsage Tokens, long Chars)> _messages = new(StringComparer.Ordinal);

        public decimal CostUsd => _messages.Values.Sum(m =>
            // The usage of a message is written when it starts: its output is estimated by the text, when that is more.
            AnthropicPricing.Cost(m.Model, m.Tokens with { OutputTokens = Math.Max(m.Tokens.OutputTokens, m.Chars / 3) }));

        public void Read(string line)
        {
            if (!line.Contains("\"assistant\"", StringComparison.Ordinal))
                return;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "assistant"
                    || !root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
                    || !message.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
                    return;
                var id = Text(message, "id") ?? $"#{_messages.Count}";
                // One message comes in several lines, one per block, each with the usage of the whole.
                var chars = _messages.TryGetValue(id, out var known) ? known.Chars : 0;
                if (message.TryGetProperty("content", out var content))
                    chars += content.GetRawText().Length;
                _messages[id] = (Text(message, "model") ?? model, AnthropicPricing.Tokens(usage), chars);
            }
            catch (JsonException)
            {
                // Not a line of the protocol.
            }
        }

        private static string? Text(JsonElement parent, string name) =>
            parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }
}

namespace Capataz.Core.Privacy;

/// <summary>What a provider does with the content it receives.</summary>
public enum DataUse
{
    /// <summary>Nothing says what it does: refused by every restricted level.</summary>
    Unknown,
    /// <summary>May train models on it, without a setting Capataz can rely on.</summary>
    Trains,
    /// <summary>Depends on the plan or on a setting of the account, which Capataz cannot read.</summary>
    AccountSetting,
    /// <summary>Its terms say it does not train on it.</summary>
    NoTraining,
    /// <summary>The model runs on this machine.</summary>
    Local,
}

/// <param name="Source">Where the terms are; null when nothing was published or the user stated it.</param>
/// <param name="CheckedOn">The day the source was read (ISO).</param>
public sealed record ProviderDataPolicy(DataUse Use, string? Source = null, string? CheckedOn = null);

/// <summary>
/// The data policy of each provider, from its published terms. Update the source and the date together; what the terms do
/// not say stays <see cref="DataUse.Unknown"/>.
/// </summary>
public static class ProviderDataPolicies
{
    private const string Read = "2027-01-01";

    private static readonly Dictionary<string, ProviderDataPolicy> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        // Commercial terms. The subscription of the CLI has a training setting of its own.
        [AnthropicOptions.ProviderName] = new(DataUse.NoTraining, "https://code.claude.com/docs/en/data-usage", Read),
        ["claude"] = new(DataUse.AccountSetting, "https://code.claude.com/docs/en/data-usage", Read),
        ["codex"] = new(DataUse.AccountSetting, "https://help.openai.com/en/articles/11369540-using-codex-with-your-chatgpt-plan", Read),
        // Unpaid quota trains. Whether the key has billing cannot be read from it.
        ["gemini"] = new(DataUse.AccountSetting, "https://aistudio.google.com/docs/terms", Read),
        ["dsh"] = new(DataUse.Trains, "https://cdn.deepseek.com/policies/en-US/deepseek-privacy-policy.html", Read),
        // Each model is served by others, with terms of their own.
        ["openrouter"] = new(DataUse.AccountSetting, "https://openrouter.ai/docs/guides/privacy/data-collection", Read),
        ["copilot"] = new(DataUse.AccountSetting, "https://docs.github.com/en/copilot/how-tos/manage-your-account/manage-policies", Read),
        [Antigravity] = new(DataUse.AccountSetting, "https://antigravity.google/terms", Read),
        // These pages speak of retention and say nothing of training.
        ["groq"] = new(DataUse.Unknown, "https://console.groq.com/docs/your-data", Read),
        ["cerebras"] = new(DataUse.Unknown, "https://www.cerebras.ai/privacy-policy", Read),
        // Answers inside the server, for the tests.
        ["fake"] = new(DataUse.Local),
    };

    private const string Antigravity = "antigravity";
    private const string OllamaTerms = "https://docs.ollama.com/faq";

    /// <param name="provider">The name of a worker, lead or text provider.</param>
    /// <param name="model">The model of the call; null = the one configured.</param>
    /// <param name="choosing">The model is not decided yet: what was stated of any model of the provider counts.</param>
    public static ProviderDataPolicy Of(string provider, string? model, CapatazOptions options, bool choosing = false)
    {
        provider = provider.Trim();
        var profile = options.Antigravity.Profiles.Keys.Contains(provider, StringComparer.OrdinalIgnoreCase);
        // A profile is also covered by what is said of Antigravity.
        string[] names = profile ? [provider, Antigravity] : [provider];
        if (Stated(options.Privacy.LocalProviders, names, model, choosing))
            return new(DataUse.Local);
        if (Stated(options.Privacy.NoTrainingProviders, names, model, choosing))
            return new(DataUse.NoTraining);

        if (Is(provider, "ollama"))
            return !IsThisMachine(options.Ollama.BaseUrl) ? new(DataUse.Unknown)
                // A cloud model is served by Ollama's own hosts, through the local server.
                : IsCloud(model ?? options.Ollama.Model) ? new(DataUse.NoTraining, OllamaTerms, Read)
                : new(DataUse.Local, OllamaTerms, Read);
        // Gemini on the free tier only: known to train.
        if (Is(provider, "gemini") && options.Gemini.FreeTierOnly)
            return Known["gemini"] with { Use = DataUse.Trains };
        // A command or an agent of the configuration may use the name of a built-in worker.
        if (options.Workers.Any(w => Is(w.Key, provider) && w.Value.Command is not null)
            || options.AcpWorkers.Keys.Contains(provider, StringComparer.OrdinalIgnoreCase))
            return new(DataUse.Unknown);
        if (options.CompatibleProvider(provider) is { } compatible && IsThisMachine(compatible.BaseUrl))
            return new(DataUse.Local);
        return Known.GetValueOrDefault(names[^1]) ?? new(DataUse.Unknown);
    }

    /// <summary>Some entry is one of the providers, or the model of one of them written as <c>provider/model</c>.</summary>
    internal static bool Stated(IEnumerable<string> entries, string[] names, string? model, bool choosing) => entries
        .Select(e => e?.Trim() ?? "")
        .Any(e => names.Any(n => Is(e, n) || (string.IsNullOrWhiteSpace(model)
            ? choosing && e.StartsWith(n + "/", StringComparison.OrdinalIgnoreCase)
            : Is(e, $"{n}/{model.Trim()}"))));

    private static bool IsCloud(string model) =>
        model.Trim().EndsWith(":cloud", StringComparison.OrdinalIgnoreCase) || model.Trim().EndsWith("-cloud", StringComparison.OrdinalIgnoreCase);

    private static bool IsThisMachine(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsLoopback;

    private static bool Is(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

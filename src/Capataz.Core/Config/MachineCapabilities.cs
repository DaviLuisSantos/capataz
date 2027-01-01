using System.Text.Json.Nodes;
using Capataz.Core.Processes;

namespace Capataz.Core.Config;

/// <summary>
/// What this machine has: the detected layer turns off what is missing and, for a role (lead, critic, router) whose
/// provider is missing, picks one the machine has; it never turns anything on.
/// </summary>
public sealed record MachineCapabilities(
    bool OllamaUp,
    bool OpenCodeFound,
    bool OpenRouterKey,
    string? AgyPath,
    string? DshPath,
    IReadOnlyDictionary<string, string> Notes,
    bool ClaudeFound = false,
    bool CodexFound = false,
    bool GeminiKey = false);

public static class CapabilityProbe
{
    /// <summary>Longest wait for the local Ollama to answer before it counts as down.</summary>
    public static readonly TimeSpan OllamaTimeout = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// Looks at the machine. <paramref name="baseAndMachine"/> is the merged base and machine layers (each
    /// <c>{"Capataz": {...}}</c>), used to read the configured executables, URL and key variable.
    /// <paramref name="httpOk"/> gets the URL and the timeout, and says whether the address answered.
    /// </summary>
    public static MachineCapabilities Probe(
        JsonObject baseAndMachine, Func<string, string?> env, Func<string, string?> resolveExe, Func<string, TimeSpan, bool> httpOk)
    {
        var notes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var ollamaUrl = Text(baseAndMachine, "Ollama", "BaseUrl") ?? new OllamaOptions().BaseUrl;
        var ollamaUp = SafeHttp(httpOk, ollamaUrl.TrimEnd('/') + "/api/tags");
        if (!ollamaUp)
            notes["Ollama"] = $"sem resposta em {ollamaUrl} em {OllamaTimeout.TotalSeconds:0.#}s";

        var opencodeExe = Text(baseAndMachine, "OpenCode", "Executable") ?? new OpenCodeOptions().Executable;
        var opencodeFound = resolveExe(opencodeExe) is not null;
        if (!opencodeFound)
            notes["OpenCode"] = $"executável '{opencodeExe}' não encontrado";

        var keyVariable = Text(baseAndMachine, "OpenRouter", "ApiKeyVariable") ?? new OpenRouterOptions().ApiKeyVariable;
        var openRouterKey = !string.IsNullOrWhiteSpace(env(keyVariable));
        if (!openRouterKey)
            notes["OpenRouter"] = $"variável {keyVariable} vazia";

        var agyExe = Text(baseAndMachine, "Antigravity", "Executable") ?? new AntigravityOptions().Executable;
        var agyPath = resolveExe(agyExe);
        if (agyPath is null && env("LOCALAPPDATA") is { Length: > 0 } localAppData)
            agyPath = resolveExe(Path.Combine(localAppData, "agy", "bin", "agy.exe"));
        if (agyPath is null)
            notes["Antigravity"] = $"executável '{agyExe}' não encontrado";

        var claudeExe = Text(baseAndMachine, "ClaudeWorker", "Executable") ?? new ClaudeWorkerOptions().Executable;
        var claudeFound = resolveExe(claudeExe) is not null;
        if (!claudeFound)
            notes["Claude"] = $"executável '{claudeExe}' não encontrado";

        var codexExe = Text(baseAndMachine, "CodexExecutable") ?? new CapatazOptions().CodexExecutable;
        var codexFound = resolveExe(codexExe) is not null;
        if (!codexFound)
            notes["Codex"] = $"executável '{codexExe}' não encontrado";

        var geminiVariable = Text(baseAndMachine, "Gemini", "ApiKeyVariable") is { Length: > 0 } g ? g : new GeminiOptions().ApiKeyVariable;
        var geminiKey = !string.IsNullOrWhiteSpace(env(geminiVariable));
        if (!geminiKey)
            notes["Gemini"] = $"variável {geminiVariable} vazia";

        var dshExe = Text(baseAndMachine, "Dsh", "Executable") is { Length: > 0 } configured ? configured : new DshOptions().Executable;
        var dshPath = resolveExe(dshExe);
        if (dshPath is null)
            notes["Dsh"] = $"executável '{dshExe}' não encontrado";

        return new MachineCapabilities(ollamaUp, opencodeFound, openRouterKey, agyPath, dshPath, notes, claudeFound, codexFound, geminiKey);
    }

    /// <summary>The real probe: PATH lookup, real environment and a short-lived HTTP client.</summary>
    public static MachineCapabilities ProbeLocal(JsonObject baseAndMachine) =>
        Probe(baseAndMachine, Environment.GetEnvironmentVariable, ExecutableResolver.Resolve, HttpGetOk);

    private static bool HttpGetOk(string url, TimeSpan timeout)
    {
        try
        {
            using var client = new HttpClient { Timeout = timeout };
            using var response = client.GetAsync(url).GetAwaiter().GetResult();
            return response.IsSuccessStatusCode;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool SafeHttp(Func<string, TimeSpan, bool> httpOk, string url)
    {
        try
        {
            return httpOk(url, OllamaTimeout);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string? Text(JsonObject root, params string[] path) =>
        DetectedLayer.Find(root, [CapatazOptions.Section, .. path]) is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

public static class DetectedLayer
{
    /// <summary>
    /// The detected layer (<c>{"Capataz": {...}}</c>): switches off what <paramref name="caps"/> says is missing, each
    /// rule only when the machine layer does not set that key. It never switches anything on.
    /// </summary>
    public static JsonObject Build(JsonObject @base, JsonObject machine, MachineCapabilities caps)
    {
        var detected = new JsonObject();
        // The layer below the machine is what the code gives plus the base: a key the base leaves out still has its code value.
        var lowest = ConfigLayers.Merge(CodeDefaults.Build(), @base);
        var withCode = ConfigLayers.Merge(lowest, machine);
        // Whether the user chose a value (an executable, the explorer): the code's own default never counts as a choice.
        var baseAndMachine = ConfigLayers.Merge(@base, machine);

        void Set(JsonNode? value, params string[] path)
        {
            if (Find(machine, [CapatazOptions.Section, .. path]) is not null)
                return;
            var node = detected;
            var full = new[] { CapatazOptions.Section }.Concat(path).ToArray();
            for (var i = 0; i < full.Length - 1; i++)
            {
                if (node[full[i]] is not JsonObject next)
                    node[full[i]] = next = new JsonObject();
                node = next;
            }
            node[full[^1]] = value;
        }

        void DropProvider(string provider, params string[] listPath)
        {
            var path = new[] { CapatazOptions.Section }.Concat(listPath).ToArray();
            if (Find(machine, path) is not null || Find(lowest, path) is not JsonArray list)
                return;
            var kept = list.Where(n => !(n is JsonValue v && v.TryGetValue<string>(out var s)
                                         && string.Equals(s, provider, StringComparison.OrdinalIgnoreCase)));
            if (kept.Count() == list.Count)
                return;
            Set(new JsonArray(kept.Select(n => n!.DeepClone()).ToArray()), listPath);
        }

        if (!caps.OllamaUp)
        {
            Set(false, "Ollama", "Enabled");
            DropProvider("ollama", "Router", "Providers");
            DropProvider("ollama", "Memory", "Providers");
            // Also disable any ollama providers in the new unified Providers catalog
            DisableProviderInCatalog("ollama", @base, machine, detected);
        }

        if (!caps.OpenCodeFound)
        {
            Set(false, "OpenCode", "Enabled");
            Set(false, "Workers", "opencode", "Enabled");
            // Also disable any opencode providers in the new unified Providers catalog
            DisableProviderInCatalog("opencode", @base, machine, detected);
        }

        // The explorer is a worker that runs on its own: with the opencode worker (free OpenRouter models) it needs the
        // executable and the key, otherwise every planned job would record a failed explorer run.
        if ((!caps.OpenCodeFound || !caps.OpenRouterKey)
            && Find(baseAndMachine, [CapatazOptions.Section, "Lead", "Explorer"]) is JsonValue explorer
            && explorer.TryGetValue<string>(out var explorerWorker)
            && string.Equals(explorerWorker, "opencode", StringComparison.OrdinalIgnoreCase))
            Set(null, "Lead", "Explorer");

        if (!caps.OpenRouterKey)
        {
            Set(false, "OpenRouter", "Enabled");
            DropProvider("openrouter", "Router", "Providers");
            DropProvider("openrouter", "Memory", "Providers");
            // Also disable any openrouter providers in the new unified Providers catalog
            DisableProviderInCatalog("openrouter", @base, machine, detected);
            // The HTTP worker goes with it when it has no model of another provider.
            var models = (Find(baseAndMachine, [CapatazOptions.Section, "FreeHttp", "Models"]) as JsonArray)?.Select(m => m?.ToString()) ?? new FreeHttpOptions().Models;
            if (models.All(m => m?.StartsWith("openrouter/", StringComparison.OrdinalIgnoreCase) != false))
                Set(false, "FreeHttp", "Enabled");
        }

        if (caps.AgyPath is not null)
        {
            if (Find(baseAndMachine, [CapatazOptions.Section, "Antigravity", "Executable"]) is null)
                Set(caps.AgyPath, "Antigravity", "Executable");
        }
        else if (Find(withCode, [CapatazOptions.Section, "Antigravity", "Profiles"]) is JsonObject profiles)
        {
            // Antigravity has no switch of its own: each profile is turned off.
            foreach (var profile in profiles.Select(p => p.Key))
                Set(false, "Antigravity", "Profiles", profile, "Enabled");
            // Also disable any antigravity providers in the new unified Providers catalog
            DisableProviderInCatalog("antigravity", @base, machine, detected);
        }

        if (caps.DshPath is not null && Find(baseAndMachine, [CapatazOptions.Section, "Dsh", "Executable"]) is null)
            Set(caps.DshPath, "Dsh", "Executable");
        else if (caps.DshPath is null)
        {
            // Disable dsh providers if dsh is not found
            DisableProviderInCatalog("dsh", @base, machine, detected);
        }

        SwitchRoleProvider(["Lead", "Provider"], LeadProviders);
        SwitchRoleProvider(["Critic", "Provider"], CriticProviders);
        SwitchRoleProvider(["VisualCritic", "Provider"], VisualCriticProviders);
        SwitchRoleProvider(["TextCritic", "Provider"], CriticProviders);
        // A router with its own list keeps it (the lists above were already trimmed); only the single provider is swapped.
        if (Find(withCode, [CapatazOptions.Section, "Router", "Providers"]) is not JsonArray { Count: > 0 })
            SwitchRoleProvider(["Router", "Provider"], RouterProviders);

        return detected;

        // A role whose provider the machine does not have takes the first one it has, unless the machine layer chose it.
        void SwitchRoleProvider(string[] path, string[] supported)
        {
            if (Find(machine, [CapatazOptions.Section, .. path]) is not null)
                return;
            if (Find(lowest, [CapatazOptions.Section, .. path]) is not JsonValue v || !v.TryGetValue<string>(out var current)
                || string.IsNullOrWhiteSpace(current) || IsAvailable(current, caps))
                return;
            var pick = ProviderOrder.FirstOrDefault(p => supported.Contains(p) && IsAvailable(p, caps));
            if (pick is not null)
                Set(pick, path);
        }
    }

    /// <summary>Order in which a role takes a provider the machine has.</summary>
    private static readonly string[] ProviderOrder = ["claude", "codex", "gemini", "openrouter", "ollama"];
    private static readonly string[] LeadProviders = ["claude", "codex", "gemini", "openrouter"];
    private static readonly string[] CriticProviders = ["claude", "codex", "gemini", "openrouter", "ollama"];
    private static readonly string[] VisualCriticProviders = ["claude", "codex", "gemini", "openrouter"];
    private static readonly string[] RouterProviders = ["claude", "codex", "gemini", "openrouter", "ollama"];

    /// <summary>Whether the machine has what the provider needs; a name this does not know (an ACP worker, a profile) counts as available.</summary>
    private static bool IsAvailable(string provider, MachineCapabilities caps) => provider.Trim().ToLowerInvariant() switch
    {
        "claude" => caps.ClaudeFound,
        "codex" => caps.CodexFound,
        "gemini" => caps.GeminiKey,
        "openrouter" => caps.OpenRouterKey,
        "ollama" => caps.OllamaUp,
        "dsh" => caps.DshPath is not null,
        _ => true,
    };

    /// <summary>Disables providers of a specific type in the new unified Providers catalog when the capability is missing.</summary>
    private static void DisableProviderInCatalog(string providerType, JsonObject @base, JsonObject machine, JsonObject detected)
    {
        var path = new[] { CapatazOptions.Section, "Providers" };
        // Check if machine layer already sets Providers
        if (Find(machine, path) is not null)
            return;
        
        var lowest = ConfigLayers.Merge(CodeDefaults.Build(), @base);
        var withCode = ConfigLayers.Merge(lowest, machine);
        
        // Look for providers of this type in the base layer
        if (Find(@base, path) is JsonObject baseProviders)
        {
            var updatedProviders = new JsonObject();
            bool changed = false;
            
            foreach (var provider in baseProviders)
            {
                if (provider.Value is JsonObject providerConfig &&
                    providerConfig["Type"] is JsonValue typeValue &&
                    typeValue.TryGetValue<string>(out var type) &&
                    string.Equals(type, providerType, StringComparison.OrdinalIgnoreCase))
                {
                    // Disable this provider
                    var disabledConfig = providerConfig.DeepClone();
                    disabledConfig["Enabled"] = JsonValue.Create(false);
                    updatedProviders[provider.Key] = disabledConfig;
                    changed = true;
                }
                else
                {
                    updatedProviders[provider.Key] = provider.Value!.DeepClone();
                }
            }
            
            if (changed)
            {
                var node = detected;
                var full = new[] { CapatazOptions.Section, "Providers" };
                for (var i = 0; i < full.Length - 1; i++)
                {
                    if (node[full[i]] is not JsonObject next)
                        node[full[i]] = next = new JsonObject();
                    node = next;
                }
                node[full[^1]] = updatedProviders;
            }
        }
    }

    /// <summary>The node at <paramref name="path"/>, comparing keys without regard to case; null when absent.</summary>
    internal static JsonNode? Find(JsonObject root, IReadOnlyList<string> path)
    {
        JsonNode? node = root;
        foreach (var key in path)
        {
            if (node is not JsonObject obj)
                return null;
            node = obj.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Value;
            if (node is null)
                return null;
        }
        return node;
    }
}

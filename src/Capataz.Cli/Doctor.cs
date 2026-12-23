using System.Text.Json;
using System.Text.Json.Nodes;
using Capataz.Client.I18n;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Config;
using Capataz.Core.Kinds.Engines;
using Capataz.Core.Processes;
using Capataz.Core.Workers;

namespace Capataz.Cli;

/// <summary>
/// <c>capataz doctor</c>: finds git, codex, dsh and claude, prints their versions and whether a login or key
/// is present. It only ever prints yes/no for credentials, never a value or a variable name.
/// </summary>
public static class Doctor
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan AuthTimeout = TimeSpan.FromSeconds(10);

    public static string ConfigPath(string? dataDirectory = null) =>
        Path.Combine(dataDirectory
            ?? Environment.GetEnvironmentVariable("Capataz__DataDirectory")
            ?? DataPaths.DefaultRoot(), "config.json");

    /// <summary>Reads a string from <c>config.json</c> by key path (case-insensitive); null when absent.</summary>
    public static string? ReadConfigString(string configPath, params string[] keys)
    {
        try
        {
            if (!File.Exists(configPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(configPath),
                new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var node = doc.RootElement;
            foreach (var key in keys)
            {
                if (node.ValueKind != JsonValueKind.Object) return null;
                var found = false;
                foreach (var prop in node.EnumerateObject())
                {
                    if (!string.Equals(prop.Name, key, StringComparison.OrdinalIgnoreCase)) continue;
                    node = prop.Value;
                    found = true;
                    break;
                }
                if (!found) return null;
            }
            return node.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(node.GetString()) ? node.GetString() : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>dsh executable: config.json <c>Capataz:Dsh:Executable</c>, then env CAPATAZ_DSH, then "dsh" on PATH.</summary>
    public static string ResolveDshName(string configPath) =>
        ReadConfigString(configPath, "Capataz", "Dsh", "Executable")
        ?? (Environment.GetEnvironmentVariable("CAPATAZ_DSH") is { Length: > 0 } env ? env : "dsh");

    /// <summary>Prints the base layer location and how many keys config.json sets on top of it.</summary>
    public static void DescribeLayers(TextWriter stdout, string configPath, string? buildRepoRoot = null)
    {
        var overridePath = ReadConfigString(configPath, "Capataz", BaseConfig.OverrideKey);
        var source = BaseConfig.Locate(overridePath, buildRepoRoot ?? BaseConfig.BuildRepoRoot(), File.Exists);
        var error = "";
        if (source.FilePath is { } file)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions
                    { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                error = Texts.T("cli-reports.doctor.baseError", ("error", ex.Message));
            }
        }
        stdout.WriteLine($"base:   {source.FilePath ?? "(embedded)"} ({source.Origin}){error}");
        stdout.WriteLine(Texts.T("cli-reports.doctor.overrides", ("n", CountKeys(configPath))));
        WarnLegacyKeys(stdout, configPath, source);
    }

    /// <summary>Legacy keys the new list settings make dead: (section, legacy key, list key that replaces them).</summary>
    private static readonly (string Section, string Legacy, string List)[] LegacyKeys =
    [
        ("Router", "Provider", "Providers"),
        ("Router", "Fallback", "Providers"),
        ("Memory", "UseOllama", "Providers"),
        ("Memory", "UseOpenRouter", "Providers"),
    ];

    /// <summary>
    /// One line per legacy key in the machine config.json that the base's list setting overrides (the cleanup of
    /// redundancies does not remove them).
    /// </summary>
    private static void WarnLegacyKeys(TextWriter stdout, string configPath, BaseConfigSource source)
    {
        try
        {
            if (!File.Exists(configPath)) return;
            var machine = Root(JsonNode.Parse(File.ReadAllText(configPath), documentOptions: LenientJson) as JsonObject);
            if (machine is null) return;
            var baseSection = LoadBase(source);
            foreach (var (section, legacy, list) in LegacyKeys)
            {
                if (Child(Child(machine, section) as JsonObject, legacy) is null) continue;
                if (Child(Child(baseSection, section) as JsonObject, list) is null) continue;
                stdout.WriteLine(Texts.T("cli-reports.doctor.legacyKey", ("section", section), ("legacy", legacy), ("list", list)));
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Unreadable files are reported elsewhere (the base error above); this check is only a hint.
        }
    }

    /// <summary>The <c>Capataz</c> section of config.json and of the base; null for a layer that cannot be read.</summary>
    private static (JsonObject? Machine, JsonObject? Base) ReadLayers(string configPath)
    {
        JsonObject? machine = null;
        JsonObject? baseLayer = null;
        try
        {
            if (File.Exists(configPath))
                machine = Root(JsonNode.Parse(File.ReadAllText(configPath), documentOptions: LenientJson) as JsonObject);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        try
        {
            var overridePath = ReadConfigString(configPath, "Capataz", BaseConfig.OverrideKey);
            baseLayer = LoadBase(BaseConfig.Locate(overridePath, BaseConfig.BuildRepoRoot(), File.Exists));
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException) { }
        return (machine, baseLayer);
    }

    private static JsonObject? LoadBase(BaseConfigSource source) =>
        Root(BaseConfig.Load(source, () =>
            System.Reflection.Assembly.GetEntryAssembly()?.GetManifestResourceStream(BaseConfig.EmbeddedResourceName)).Json);

    /// <summary>A yes/no setting, from config.json or else from the base; accepts <c>true</c> and <c>"true"</c>.</summary>
    private static bool ReadFlag(JsonObject? machine, JsonObject? baseLayer, string section, string key)
    {
        var value = Child(Child(machine, section) as JsonObject, key) ?? Child(Child(baseLayer, section) as JsonObject, key);
        return string.Equals(value?.ToString(), "true", StringComparison.OrdinalIgnoreCase);
    }

    private static JsonObject? Root(JsonObject? root) => Child(root, "Capataz") as JsonObject;

    private static JsonNode? Child(JsonObject? obj, string key) =>
        obj?.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Value;

    private static readonly JsonDocumentOptions LenientJson =
        new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    private static int CountKeys(string configPath)
    {
        try
        {
            if (!File.Exists(configPath)) return 0;
            using var doc = JsonDocument.Parse(File.ReadAllText(configPath),
                new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            return Count(doc.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return 0;
        }

        static int Count(JsonElement el) => el.ValueKind == JsonValueKind.Object
            ? el.EnumerateObject().Sum(p => p.Value.ValueKind == JsonValueKind.Object ? Count(p.Value) : 1)
            : 0;
    }

    /// <summary>
    /// What to tell the user when the machine has no provider (claude, codex, gemini key, openrouter key, ollama), or only
    /// ollama, which the lead cannot use; null when a provider exists for every role.
    /// </summary>
    public static string? NoProviderMessage(MachineCapabilities caps)
    {
        var options = Texts.T("cli-reports.doctor.providerOptions");
        var leadProvider = caps.ClaudeFound || caps.CodexFound || caps.GeminiKey || caps.OpenRouterKey;
        if (leadProvider)
            return null;
        return caps.OllamaUp
            ? Texts.T("cli-reports.doctor.noLeadProvider", ("options", options))
            : Texts.T("cli-reports.doctor.noProvider", ("options", options));
    }

    public static async Task<int> RunAsync(TextWriter stdout, string? dataDirectory, CancellationToken ct, IFreeQuotaTracker? freeQuota = null)
    {
        var configPath = ConfigPath(dataDirectory);
        stdout.WriteLine(File.Exists(configPath) ? $"config: {configPath}" : Texts.T("cli-reports.doctor.configNone", ("path", configPath)));
        DescribeLayers(stdout, configPath);
        try
        {
            var machine = File.Exists(configPath)
                ? JsonNode.Parse(File.ReadAllText(configPath), documentOptions: LenientJson) as JsonObject
                : null;
            if (NoProviderMessage(CapabilityProbe.ProbeLocal(machine ?? new JsonObject())) is { } noProvider)
                stdout.WriteLine(noProvider);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // An unreadable config.json is reported elsewhere.
        }

        var codexName = ReadConfigString(configPath, "Capataz", "CodexExecutable") ?? "codex";
        var claudeName = ReadConfigString(configPath, "Capataz", "ClaudeWorker", "Executable")
            ?? ReadConfigString(configPath, "Capataz", "Lead", "Executable") ?? "claude";
        var dshName = ResolveDshName(configPath);

        var ok = true;
        ok &= await CheckAsync(stdout, "git", "git", ["--version"], [], null, ct);
        ok &= await CheckAsync(stdout, "codex", codexName, ["--version"], ["exec", "--help"], ["--json", "--sandbox", "--model", "--config"], ct,
            login: () => EnvSet("OPENAI_API_KEY") || FileInHome(".codex", "auth.json"));
        ok &= await CheckAsync(stdout, "dsh", dshName, ["--version"], [], null, ct);
        // ANTHROPIC_API_KEY does not count as a login: Capataz removes it from every claude process.
        ok &= await CheckAsync(stdout, "claude", claudeName, ["--version"], ["--help"], ["--output-format", "--print", "--model", "--effort", "--tools"], ct,
            login: () => EnvSet(ClaudeEnvironment.OAuthToken) || FileInHome(".claude", ".credentials.json") || FileInHome(".claude.json"),
            auth: ClaudeAuthAsync);
        await CheckMergirafAsync(stdout, ReadConfigString(configPath, "Capataz", "Mergiraf"), ct);
        await CheckOpenCodeAsync(stdout, ReadConfigString(configPath, "Capataz", "OpenCode", "Executable") ?? "opencode", ct);
        stdout.WriteLine(await NarrationVoice.MissingAsync(new ProcessCommandRunner(), Environment.CurrentDirectory, ct) is { } voice
            ? Texts.T("cli-reports.doctor.voiceMissing", ("missing", EventRenderer.VoiceMissing(voice)), ("command", NarrationVoice.Install))
            : Texts.T("cli-reports.doctor.voiceOk"));
        var openRouterKey = ReadConfigString(configPath, "Capataz", "OpenRouter", "ApiKeyVariable") ?? "OPENROUTER_API_KEY";
        stdout.WriteLine(Texts.T("cli-reports.doctor.openRouterKey", ("value", Texts.T(EnvSet(openRouterKey) ? "cli-reports.doctor.yes" : "cli-reports.doctor.no"))));
        DescribeFreeQuotas(stdout, configPath, freeQuota);
        var stripped = ClaudeEnvironment.PresentInEnvironment();
        if (stripped.Count > 0)
            stdout.WriteLine(Texts.T("cli-reports.doctor.stripped", ("names", string.Join(", ", stripped))));
        return ok ? 0 : 1;
    }

    /// <summary>Free-tier guardrail status and per-provider daily/minute usage. Read from config + tracker.</summary>
    public static void DescribeFreeQuotas(TextWriter stdout, string configPath, IFreeQuotaTracker? freeQuota = null)
    {
        stdout.WriteLine(Texts.T("cli-reports.doctor.freeQuotas"));
        var (machine, baseLayer) = ReadLayers(configPath);
        var freeTierOnly = ReadFlag(machine, baseLayer, "Gemini", "FreeTierOnly");
        var geminiEnabled = ReadFlag(machine, baseLayer, "Gemini", "Enabled");
        if (geminiEnabled && !freeTierOnly)
            stdout.WriteLine(Texts.T("cli-reports.doctor.freeTierOff"));
        else
            stdout.WriteLine(Texts.T("cli-reports.doctor.freeTierOnly", ("value", Texts.T(freeTierOnly ? "cli-reports.doctor.on" : "cli-reports.doctor.off"))));
        IReadOnlyList<FreeQuotaSnapshot> snapshots;
        try { snapshots = freeQuota?.GetAllSnapshots() ?? []; }
        catch (Exception) { snapshots = []; }
        foreach (var snap in snapshots)
        {
            var name = snap.Provider + (snap.Model is null ? "" : $"/{snap.Model}");
            var exhausted = snap.DailyExhausted ? Texts.T("cli-reports.doctor.exhausted") : "";
            stdout.WriteLine(Texts.T("cli-reports.doctor.snapshot",
                ("name", name),
                ("today", snap.UsedRequestsToday), ("daily", snap.DailyRequestLimit?.ToString() ?? "?"),
                ("minute", snap.RequestsLastMinute), ("rpm", snap.RequestsPerMinuteLimit?.ToString() ?? "?"),
                ("tokens", snap.TokensLastMinute), ("tpm", snap.TokensPerMinuteLimit?.ToString() ?? "?"),
                ("reset", $"{snap.ResetsAt:O}")) + exhausted);
        }
        if (snapshots.Count == 0)
            stdout.WriteLine(Texts.T("cli-reports.doctor.noSnapshots"));
    }

    /// <summary>OpenCode is an optional worker: its absence never fails the check.</summary>
    private static async Task CheckOpenCodeAsync(TextWriter stdout, string executable, CancellationToken ct)
    {
        var path = ExecutableResolver.Resolve(executable);
        if (path is null)
        {
            stdout.WriteLine(Texts.T("cli-reports.doctor.openCodeMissing", ("executable", executable)));
            return;
        }
        var version = await FirstLineAsync(path, ["--version"], ct);
        stdout.WriteLine($"opencode ok  {version ?? Texts.T("cli-reports.doctor.versionUnknown")}");
    }

    /// <summary>Mergiraf is an optional structural merge driver: its absence never fails the check.</summary>
    private static async Task CheckMergirafAsync(TextWriter stdout, string? configured, CancellationToken ct)
    {
        var enabled = !string.IsNullOrWhiteSpace(configured);
        var path = Capataz.Core.Git.WorktreeManager.ResolveMergiraf(enabled ? configured : "auto");
        if (path is null)
        {
            stdout.WriteLine(enabled
                ? Texts.T("cli-reports.doctor.mergirafConfiguredMissing", ("configured", configured))
                : Texts.T("cli-reports.doctor.mergirafMissing"));
            return;
        }
        var version = await FirstLineAsync(path, ["--version"], ct);
        stdout.WriteLine(Texts.T("cli-reports.doctor.mergirafOk", ("version", version ?? Texts.T("cli-reports.doctor.versionUnknown")), ("state", Texts.T(enabled ? "cli-reports.doctor.mergirafEnabled" : "cli-reports.doctor.mergirafOptional"))));
    }

    private static async Task<bool> CheckAsync(
        TextWriter stdout,
        string label,
        string executable,
        IReadOnlyList<string> versionArgs,
        IReadOnlyList<string> helpArgs,
        string[]? expectedFlags,
        CancellationToken ct,
        Func<bool>? login = null,
        Func<string, CancellationToken, Task<string?>>? auth = null)
    {
        var path = ExecutableResolver.Resolve(executable);
        if (path is null)
        {
            stdout.WriteLine($"{label,-7} {Texts.T("cli-reports.doctor.missing", ("executable", executable))}");
            return false;
        }

        var version = await FirstLineAsync(path, versionArgs, ct);
        var line = $"{label,-7} ok  {version ?? Texts.T("cli-reports.doctor.versionUnknown")}";

        if (helpArgs.Count > 0 && expectedFlags is { Length: > 0 })
        {
            var help = await RunAsync(path, helpArgs, ct);
            var missing = expectedFlags.Where(f => !help.Contains(f, StringComparison.Ordinal)).ToList();
            line += missing.Count == 0 ? Texts.T("cli-reports.doctor.flagsOk") : Texts.T("cli-reports.doctor.flagsMissing", ("flags", string.Join(", ", missing)));
        }

        // The CLI's own account status, when it has one; otherwise only whether a login file or key is present.
        if (auth is not null && await auth(path, ct) is { } status)
            line += Texts.T("cli-reports.doctor.auth", ("status", status));
        else if (login is not null)
            line += Texts.T(login() ? "cli-reports.doctor.loginYes" : "cli-reports.doctor.loginNo");
        stdout.WriteLine(line);
        return true;
    }

    /// <summary>
    /// `claude auth status --json`, run with the environment Capataz gives claude (no API key), as "logged in (method,
    /// plan)" or "not logged in"; null when the CLI has no such command or its answer cannot be read.
    /// </summary>
    private static async Task<string?> ClaudeAuthAsync(string path, CancellationToken ct)
    {
        try
        {
            var r = await Proc.RunAsync(
                path, ["auth", "status", "--json"], Environment.CurrentDirectory, ClaudeEnvironment.Overrides(), AuthTimeout, ct);
            return r.TimedOut ? null : DescribeClaudeAuth(r.StdOut);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the JSON of `claude auth status`. Only <c>loggedIn</c>, <c>authMethod</c> and <c>subscriptionType</c> are
    /// used: the account's e-mail and organization are never printed. Null when the output is not that JSON.
    /// </summary>
    public static string? DescribeClaudeAuth(string output)
    {
        var start = output.IndexOf('{');
        var end = output.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            using var doc = JsonDocument.Parse(output[start..(end + 1)]);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("loggedIn", out var logged)
                || logged.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return null;
            if (logged.ValueKind == JsonValueKind.False)
                return Texts.T("cli-reports.doctor.notLoggedIn");
            var details = new[] { Text(root, "authMethod"), Text(root, "subscriptionType") }
                .Where(d => d is not null).ToList();
            return details.Count == 0 ? Texts.T("cli-reports.doctor.loggedIn") : Texts.T("cli-reports.doctor.loggedInWith", ("details", string.Join(", ", details)));
        }
        catch (JsonException)
        {
            return null;
        }

        static string? Text(JsonElement el, string name) =>
            el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
                ? v.GetString()!.Trim()
                : null;
    }

    private static async Task<string?> FirstLineAsync(string path, IReadOnlyList<string> args, CancellationToken ct) =>
        (await RunAsync(path, args, ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();

    private static async Task<string> RunAsync(string path, IReadOnlyList<string> args, CancellationToken ct)
    {
        try
        {
            var r = await Proc.RunAsync(path, args, Environment.CurrentDirectory, null, CommandTimeout, ct);
            return r.StdOut + r.StdErr;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return "";
        }
    }

    private static bool EnvSet(string name) => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name));

    private static bool FileInHome(params string[] parts)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return !string.IsNullOrEmpty(home) && File.Exists(Path.Combine(new[] { home }.Concat(parts).ToArray()));
    }
}

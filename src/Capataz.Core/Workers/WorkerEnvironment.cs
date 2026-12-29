using System.Diagnostics;

namespace Capataz.Core.Workers;

/// <summary>
/// Environment overrides for agent processes: the keys of AI providers are not inherited, and every agent process knows
/// it is a Capataz worker. The project's own variables stay: the tests a worker runs may need them.
/// </summary>
public static class WorkerEnvironment
{
    /// <summary>"1" in every agent process.</summary>
    public const string WorkerFlag = "CAPATAZ_WORKER";

    private static readonly object Gate = new();

    private static readonly HashSet<string> Keys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "OPENAI_API_KEY", "CODEX_API_KEY", "GEMINI_API_KEY", "GOOGLE_API_KEY",
        "OPENROUTER_API_KEY", "DEEPSEEK_API_KEY", "CEREBRAS_API_KEY", "GROQ_API_KEY", "CAPATAZ_ANTHROPIC_API_KEY", "CAPATAZ_TOKEN",
        "Capataz__Fleet__Token",
    };

    /// <summary>The known provider keys plus the registered ones (a snapshot).</summary>
    public static IReadOnlyCollection<string> KnownKeys
    {
        get
        {
            lock (Gate)
                return Keys.ToArray();
        }
    }

    /// <summary>Adds the variables that hold the keys of configured providers; empty names are ignored.</summary>
    public static void Register(IEnumerable<string> variables)
    {
        var names = variables.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).ToList();
        lock (Gate)
            Keys.UnionWith(names);
    }

    /// <summary>
    /// Each known key not in <paramref name="keep"/> mapped to null (removed). Without
    /// <paramref name="workingDirectory"/>, PWD is removed; with it, PWD is that directory.
    /// </summary>
    public static Dictionary<string, string?> Overrides(IEnumerable<string>? keep = null, string? workingDirectory = null)
    {
        var kept = new HashSet<string>(keep ?? [], StringComparer.OrdinalIgnoreCase);
        var overrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in KnownKeys)
        {
            if (!kept.Contains(name))
                overrides[name] = null;
        }
        overrides["PWD"] = workingDirectory;
        overrides[WorkerFlag] = "1";
        return overrides;
    }

    public static void Apply(ProcessStartInfo psi, IReadOnlyDictionary<string, string?> overrides)
    {
        foreach (var (name, value) in overrides)
        {
            if (value is null)
                psi.Environment.Remove(name);
            else
                psi.Environment[name] = value;
        }
    }
}

using System.Collections;

namespace Capataz.Core.Workers;

/// <summary>
/// Environment overrides for every `claude` child process (lead and escalation worker): the call must use the
/// subscription login, never an API key, and must not inherit the settings of a Claude Code session that started
/// the server.
/// </summary>
public static class ClaudeEnvironment
{
    /// <summary>Kept: it is the subscription's own login token (`claude setup-token`), not API billing.</summary>
    public const string OAuthToken = "CLAUDE_CODE_OAUTH_TOKEN";

    /// <summary>Variables removed from the child: <c>ANTHROPIC_API_KEY</c>, <c>CLAUDECODE</c> and every <c>CLAUDE_CODE_*</c> except the OAuth token.</summary>
    public static IReadOnlyList<string> Stripped(IDictionary? environment = null)
    {
        var names = new List<string> { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "ANTHROPIC_MODEL", "CLAUDECODE" };
        foreach (DictionaryEntry e in environment ?? Environment.GetEnvironmentVariables())
        {
            var name = (string)e.Key;
            if (name.StartsWith("CLAUDE_CODE_", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(name, OAuthToken, StringComparison.OrdinalIgnoreCase)
                && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
                names.Add(name);
        }
        return names;
    }

    /// <summary>
    /// Overrides for <c>ProcessSpec.Environment</c>: those of <see cref="WorkerEnvironment"/> (provider keys removed,
    /// <c>CAPATAZ_WORKER=1</c>) plus each stripped variable mapped to null (removed). With
    /// <paramref name="stablePrefix"/>, the git instructions and per-run attachments are switched off so the prompt prefix
    /// stays identical between runs and the provider cache is reused. With <paramref name="apiKey"/>, the process bills
    /// that key and the subscription's token is removed.
    /// </summary>
    public static Dictionary<string, string?> Overrides(IDictionary? environment = null, bool stablePrefix = false, string? apiKey = null)
    {
        var overrides = WorkerEnvironment.Overrides();
        foreach (var name in Stripped(environment))
            overrides[name] = null;
        overrides.Remove(OAuthToken);
        if (apiKey is not null)
        {
            overrides["ANTHROPIC_API_KEY"] = apiKey;
            overrides[OAuthToken] = null;
        }
        if (stablePrefix)
        {
            overrides["CLAUDE_CODE_DISABLE_GIT_INSTRUCTIONS"] = "1";
            overrides["CLAUDE_CODE_DISABLE_ATTACHMENTS"] = "1";
        }
        return overrides;
    }

    /// <summary>Stripped variables that are actually set in the given (or current) environment.</summary>
    public static IReadOnlyList<string> PresentInEnvironment(IDictionary? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariables();
        return Stripped(environment)
            .Where(n => environment.Keys.Cast<string>().Any(k => string.Equals(k, n, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(environment[k] as string)))
            .ToList();
    }
}

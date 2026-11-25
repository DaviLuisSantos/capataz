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

    /// <summary>Overrides for <c>ProcessSpec.Environment</c>: each stripped variable mapped to null (removed).</summary>
    public static Dictionary<string, string?> Overrides(IDictionary? environment = null) =>
        Stripped(environment).ToDictionary(n => n, _ => (string?)null, StringComparer.OrdinalIgnoreCase);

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

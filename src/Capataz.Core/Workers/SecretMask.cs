using System.Text.RegularExpressions;

namespace Capataz.Core.Workers;

/// <summary>Masks the secrets that commonly show up in a command line or an error message before they are stored or shown.</summary>
public static partial class SecretMask
{
    public const string Mask = "***";

    /// <summary>The text with bearer tokens, <c>sk-</c> and <c>ghp_</c> keys and key/token/password/secret assignments masked.</summary>
    public static string? Apply(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        text = Bearer().Replace(text, "Bearer " + Mask);
        text = ApiKey().Replace(text, "$1" + Mask);
        text = GitHubToken().Replace(text, "$1" + Mask);
        text = Assignment().Replace(text, "$1=" + Mask);
        return text;
    }

    [GeneratedRegex(@"\bBearer\s+[A-Za-z0-9._~+/=\-]{6,}", RegexOptions.IgnoreCase)]
    private static partial Regex Bearer();

    [GeneratedRegex(@"\b(sk-)[A-Za-z0-9_\-]{6,}")]
    private static partial Regex ApiKey();

    [GeneratedRegex(@"\b(gh[pousr]_|github_pat_)[A-Za-z0-9_]{6,}")]
    private static partial Regex GitHubToken();

    // name=value where the name holds key, token, password or secret; the value is quoted or runs to the next space.
    [GeneratedRegex(@"([A-Za-z0-9_.\-]*(?:key|token|password|passwd|secret)[A-Za-z0-9_.\-]*)=(?:""[^""]*""|'[^']*'|[^\s""']+)",
        RegexOptions.IgnoreCase)]
    private static partial Regex Assignment();
}

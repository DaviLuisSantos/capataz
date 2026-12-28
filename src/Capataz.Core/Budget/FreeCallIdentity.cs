using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Capataz.Core.Budget;

/// <summary>
/// Identity of a free call: calls with the same session, task, provider and (for Gemini) model share one key.
/// </summary>
public static class FreeCallIdentity
{
    /// <summary>Lowercase SHA-256 hex of the JSON array of normalized components.</summary>
    public static string Key(string session, string taskId, string provider, string? model)
    {
        var normalizedProvider = provider.ToLowerInvariant();
        var components = new List<string?> { session, taskId, normalizedProvider };
        if (normalizedProvider == "gemini")
            components.Add(model?.ToLowerInvariant());
        var json = JsonSerializer.Serialize(components);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
    }
}

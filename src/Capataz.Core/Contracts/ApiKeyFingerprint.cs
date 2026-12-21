using System.Security.Cryptography;
using System.Text;

namespace Capataz.Core.Contracts;

/// <summary>Non-reversible fingerprint of an API key so spend can be grouped without storing the secret.</summary>
public static class ApiKeyFingerprint
{
    /// <summary>Returns the first 12 lowercase hex characters of the key's SHA-256 hash, or an empty string if null or empty.</summary>
    public static string Of(string? key)
    {
        if (string.IsNullOrEmpty(key))
            return string.Empty;

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexStringLower(hash.AsSpan(0, 6));
    }
}

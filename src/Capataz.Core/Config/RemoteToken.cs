using System.Security.Cryptography;
using System.Text;

namespace Capataz.Core.Config;

/// <summary>
/// The access token of remote mode: 32 random bytes, base64url, kept in <c>&lt;data&gt;/remote-token</c> (readable only
/// by the user on Unix; on Windows the data directory already lives in the user's profile). Created on first use.
/// Reads are cached by the file's write time, so a rotation from the CLI takes effect without restarting the server.
/// </summary>
public class RemoteToken(string dataDirectory, string fileName = RemoteToken.FileName)
{
    public const string FileName = "remote-token";

    private readonly Lock _lock = new();
    private string? _cached;
    private DateTime _cachedStamp;

    public string FilePath { get; } = Path.Combine(dataDirectory, fileName);

    /// <summary>The current token, creating the file when it does not exist yet.</summary>
    public string GetOrCreate()
    {
        lock (_lock)
        {
            if (Read() is { } existing)
                return existing;
            return WriteNew();
        }
    }

    /// <summary>Replaces the token with a new one; the old one stops working at once.</summary>
    public string Rotate()
    {
        lock (_lock)
            return WriteNew();
    }

    /// <summary>Whether <paramref name="candidate"/> is the current token (constant-time; false when there is no token).</summary>
    public bool Matches(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate))
            return false;
        string? current;
        lock (_lock)
            current = Read();
        if (current is null)
            return false;
        // Hashing first gives both sides the same length, so the comparison leaks nothing, not even the length.
        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(candidate)),
            SHA256.HashData(Encoding.UTF8.GetBytes(current)));
    }

    /// <summary>The current token; null when there is none yet.</summary>
    public string? Current()
    {
        lock (_lock)
            return Read();
    }

    private string? Read()
    {
        try
        {
            if (!File.Exists(FilePath))
                return null;
            var stamp = File.GetLastWriteTimeUtc(FilePath);
            if (_cached is not null && stamp == _cachedStamp)
                return _cached;
            var text = File.ReadAllText(FilePath).Trim();
            if (text.Length == 0)
                return null;
            _cached = text;
            _cachedStamp = stamp;
            return text;
        }
        catch (IOException)
        {
            return _cached;
        }
    }

    private string WriteNew()
    {
        var token = NewSecret();
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + ".tmp";
        WritePrivate(temp, token);
        File.Move(temp, FilePath, overwrite: true);
        _cached = token;
        _cachedStamp = File.GetLastWriteTimeUtc(FilePath);
        return token;
    }

    internal static string NewSecret() => Base64Url(RandomNumberGenerator.GetBytes(32));

    /// <summary>Writes a file only the user can read.</summary>
    internal static void WritePrivate(string path, string text)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(path, text);
            return;
        }
        // Created with mode 0600 from the start, so it is never readable by others, even briefly.
        using var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        stream.Write(Encoding.UTF8.GetBytes(text));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// The token other installations send their usage data with, in <c>&lt;data&gt;/fleet-token</c>. It opens nothing else:
/// the remote token would let them run jobs here.
/// </summary>
public sealed class FleetToken(string dataDirectory) : RemoteToken(dataDirectory, FleetToken.TokenFile)
{
    public const string TokenFile = "fleet-token";
}

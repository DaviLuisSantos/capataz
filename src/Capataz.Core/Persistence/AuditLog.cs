using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Capataz.Core.Persistence;

/// <summary>One sensitive action: never the token, a secret or the text of a request.</summary>
/// <param name="Target">The ids in the address (job, project, provider) or the folder of a local Git action.</param>
/// <param name="Origin"><c>local</c>, <c>cli</c> or the address of the other machine.</param>
/// <param name="Token">See <see cref="AuditLog.TokenId"/>; null when none was needed or the one presented was wrong.</param>
/// <param name="Result"><c>done</c>, <c>refused</c> or <c>failed</c>.</param>
/// <param name="Status">The HTTP status answered; null outside HTTP.</param>
public sealed record AuditEntry(
    DateTimeOffset At, string Action, string? Target, string Origin, string? Token, string Result, int? Status = null);

/// <summary>
/// Who did what, one JSON per line in <c>&lt;data&gt;/audit.jsonl</c>; past <paramref name="maxBytes"/> it becomes
/// <c>audit.jsonl.1</c>, which replaces the one before. The server and the CLI both write to it.
/// </summary>
public sealed class AuditLog(string dataDirectory, long maxBytes = 5 * 1024 * 1024)
{
    public const string FileName = "audit.jsonl";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Lock _lock = new();

    public string FilePath { get; } = Path.Combine(dataDirectory, FileName);

    private string OlderPath => FilePath + ".1";

    /// <summary>Throws <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when it cannot be written.</summary>
    public void Append(AuditEntry entry)
    {
        var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry, Json) + "\n");
        lock (_lock)
        {
            Directory.CreateDirectory(dataDirectory);
            if (File.Exists(FilePath) && new FileInfo(FilePath).Length + line.Length > maxBytes)
                File.Move(FilePath, OlderPath, overwrite: true);
            using var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            stream.Write(line);
        }
    }

    /// <summary>The last <paramref name="count"/> entries, oldest first. A line cut by a crash is skipped.</summary>
    public IReadOnlyList<AuditEntry> Last(int count)
    {
        var entries = new List<AuditEntry>();
        lock (_lock)
        {
            foreach (var path in new[] { OlderPath, FilePath })
            {
                if (!File.Exists(path))
                    continue;
                using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                while (reader.ReadLine() is { } line)
                {
                    try
                    {
                        if (JsonSerializer.Deserialize<AuditEntry>(line, Json) is { } entry)
                            entries.Add(entry);
                    }
                    catch (JsonException) { }
                }
            }
        }
        return [.. entries.TakeLast(count)];
    }

    /// <summary>Tells one token from another without revealing it: the start of its SHA-256.</summary>
    public static string TokenId(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)))[..8];
}

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Capataz.Core.Config;

/// <summary>One access of another machine. The secret itself is never here, only its SHA-256 (<paramref name="Hash"/>).</summary>
/// <param name="Id">The start of the hash, the same the record of sensitive actions shows.</param>
/// <param name="Kind"><see cref="RemoteGrants.TokenKind"/> or <see cref="RemoteGrants.SessionKind"/>.</param>
/// <param name="Name">The name given to the token; null in a session.</param>
/// <param name="Parent">The token a session was opened with: without it the session is worth nothing.</param>
/// <param name="Address">Where a session was opened from.</param>
public sealed record RemoteGrant(
    string Id, string Kind, string? Name, string Hash, string? Parent, string? Address, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

/// <summary>
/// The accesses of remote mode besides the main <see cref="RemoteToken"/>: tokens with a name and a validity, and the
/// browser sessions opened with a token. Kept in <c>&lt;data&gt;/remote-grants.json</c>, which the server and the CLI both
/// write; a change made by one is seen by the other on the next request.
/// </summary>
public sealed class RemoteGrants(string dataDirectory, RemoteToken main, TimeProvider time)
{
    public const string FileName = "remote-grants.json";
    public const string TokenKind = "token";
    public const string SessionKind = "session";
    public const int MaxTokenDays = 3650;
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);

    /// <summary>Above this the oldest session leaves: whoever opens them in a loop must not grow the file forever.</summary>
    private const int MaxSessions = 100;
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Lock _lock = new();
    private IReadOnlyList<RemoteGrant> _cached = [];
    private (DateTime Stamp, long Length)? _cachedStamp;

    public string FilePath { get; } = Path.Combine(dataDirectory, FileName);

    /// <summary>The valid ones, tokens first. The main token is not here: it has no validity and is replaced, not revoked.</summary>
    public IReadOnlyList<RemoteGrant> List()
    {
        lock (_lock)
        {
            var all = Read();
            return [.. Valid(all).OrderBy(g => g.Kind == SessionKind).ThenBy(g => g.CreatedAt)];
        }
    }

    /// <summary>Whether the secret is the main token, or a token or session still valid.</summary>
    public bool Accepts(string? secret) => main.Matches(secret) || Find(secret) is not null;

    /// <summary>Creates a token and returns its secret, which cannot be read again.</summary>
    public (string Secret, RemoteGrant Grant) AddToken(string name, int days)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(days, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(days, MaxTokenDays);
        var now = time.GetUtcNow();
        var (secret, grant) = New(TokenKind, name.Trim(), null, null, now, now.AddDays(days));
        Change(all => [.. all, grant]);
        return (secret, grant);
    }

    /// <summary>
    /// Opens a browser session with a token, never past the validity of the token. Null when <paramref name="token"/> is not
    /// one (a session does not open another). <paramref name="previous"/> is the session the browser already had: it is closed.
    /// </summary>
    public (string Secret, RemoteGrant Grant)? OpenSession(string token, string? address, string? previous)
    {
        var now = time.GetUtcNow();
        var expires = now + SessionLifetime;
        if (!main.Matches(token))
        {
            if (Find(token) is not { Kind: TokenKind } parent)
                return null;
            if (parent.ExpiresAt < expires)
                expires = parent.ExpiresAt;
        }
        var (secret, grant) = New(SessionKind, null, HashOf(token), address, now, expires);
        var old = previous is null ? null : HashOf(previous);
        Change(all =>
        {
            var kept = all.Where(g => g.Kind != SessionKind || g.Hash != old).ToList();
            var sessions = kept.Where(g => g.Kind == SessionKind).OrderBy(g => g.CreatedAt).ToList();
            foreach (var oldest in sessions.Take(sessions.Count - MaxSessions + 1))
                kept.Remove(oldest);
            return [.. kept, grant];
        });
        return (secret, grant);
    }

    /// <summary>Ends a token, with the sessions opened with it, or one session. Null when no valid one has the id.</summary>
    public RemoteGrant? Revoke(string id)
    {
        RemoteGrant? revoked = null;
        Change(all =>
        {
            revoked = all.FirstOrDefault(g => string.Equals(g.Id, id, StringComparison.OrdinalIgnoreCase));
            return revoked is null ? all : [.. all.Where(g => g != revoked && g.Parent != revoked.Hash)];
        });
        return revoked;
    }

    private RemoteGrant? Find(string? secret)
    {
        if (string.IsNullOrEmpty(secret))
            return null;
        // Compared by hash: the time a mismatch takes says nothing about the secret.
        var hash = HashOf(secret);
        lock (_lock)
            return Valid(Read()).FirstOrDefault(g => g.Hash == hash);
    }

    private IReadOnlyList<RemoteGrant> Valid(IReadOnlyList<RemoteGrant> all)
    {
        var now = time.GetUtcNow();
        var current = main.Current() is { } token ? HashOf(token) : null;
        var tokens = all.Where(g => g.Kind == TokenKind && g.ExpiresAt > now).ToList();
        return
        [
            .. tokens,
            .. all.Where(g => g.Kind == SessionKind && g.ExpiresAt > now && g.Parent is not null
                && (g.Parent == current || tokens.Any(t => t.Hash == g.Parent))),
        ];
    }

    private static (string, RemoteGrant) New(
        string kind, string? name, string? parent, string? address, DateTimeOffset now, DateTimeOffset expires)
    {
        var secret = RemoteToken.NewSecret();
        var hash = HashOf(secret);
        return (secret, new RemoteGrant(hash[..8], kind, name, hash, parent, address, now, expires));
    }

    private static string HashOf(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <summary>Reads, changes and writes with the file locked to the other processes; what is no longer valid is left out.</summary>
    private void Change(Func<IReadOnlyList<RemoteGrant>, IReadOnlyList<RemoteGrant>> change)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(dataDirectory);
            using var held = LockFile();
            _cachedStamp = null;
            var all = change(Valid(Read(throwOnFailure: true)));
            var temp = FilePath + ".tmp";
            RemoteToken.WritePrivate(temp, JsonSerializer.Serialize(all, Json));
            File.Move(temp, FilePath, overwrite: true);
            _cachedStamp = null;
        }
    }

    private FileStream LockFile()
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (waited.Elapsed < LockWait)
            {
                Thread.Sleep(20);
            }
        }
    }

    private IReadOnlyList<RemoteGrant> Read(bool throwOnFailure = false)
    {
        try
        {
            var info = new FileInfo(FilePath);
            if (!info.Exists)
                return [];
            var stamp = (info.LastWriteTimeUtc, info.Length);
            if (_cachedStamp == stamp)
                return _cached;
            using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            _cached = JsonSerializer.Deserialize<List<RemoteGrant>>(stream, Json) ?? [];
            _cachedStamp = stamp;
            return _cached;
        }
        catch (JsonException)
        {
            // Nobody gets in with a file that cannot be understood; the main token still works.
            return [];
        }
        catch (Exception ex) when (!throwOnFailure && ex is IOException or UnauthorizedAccessException)
        {
            return _cached;
        }
    }
}

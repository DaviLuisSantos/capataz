namespace Capataz.Core.Workers;

/// <summary>
/// Conversations a worker of an HTTP API holds in memory to continue later. A task forgets its own when it ends; the number
/// and the age bound what is left behind.
/// </summary>
internal sealed class KeptConversations<T>(TimeProvider time) where T : class
{
    private const int Max = 16;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
    private readonly Dictionary<string, (T Conversation, string RootDir, DateTimeOffset At)> _kept = new(StringComparer.Ordinal);

    public void Forget(string sessionId)
    {
        lock (_kept)
            _kept.Remove(sessionId);
    }

    /// <summary>Removes and returns the conversation; null when it is unknown, expired or of another folder.</summary>
    public T? Take(string sessionId, string rootDir)
    {
        lock (_kept)
        {
            return _kept.Remove(sessionId, out var kept) && kept.RootDir == rootDir && time.GetUtcNow() - kept.At < Lifetime
                ? kept.Conversation
                : null;
        }
    }

    public void Keep(string sessionId, string rootDir, T conversation)
    {
        lock (_kept)
        {
            var now = time.GetUtcNow();
            foreach (var (id, old) in _kept.ToList())
                if (now - old.At >= Lifetime)
                    _kept.Remove(id);
            while (_kept.Count >= Max)
                _kept.Remove(_kept.MinBy(e => e.Value.At).Key);
            _kept[sessionId] = (conversation, rootDir, now);
        }
    }
}

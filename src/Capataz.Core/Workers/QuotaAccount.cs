namespace Capataz.Core.Workers;

public static class QuotaAccount
{
    /// <summary>
    /// The account a worker draws on: <c>source/scope</c> when it has both (the same scope name under two sources is
    /// two accounts), else the scope, else the source, else the worker itself.
    /// </summary>
    public static string Key(WorkerEntry entry, string worker) =>
        entry.QuotaScope is { } scope && entry.QuotaSource is { } source
            ? $"{source}/{scope}"
            : entry.QuotaScope ?? entry.QuotaSource ?? worker;
}

using Capataz.Core.Contracts;

namespace Capataz.Core.Privacy;

/// <summary>
/// The repository whose content the current work carries. It flows with the async calls, so one rule reaches the lead, the
/// workers, the critics and every failover: who chooses a provider asks <see cref="Refusal"/>, and who is about to call one
/// goes through <see cref="PassAsync"/>, which also records it.
/// </summary>
public sealed class DataScope : IDisposable
{
    public const string RefusalStart = "privacy: ";

    private static readonly AsyncLocal<DataScope?> Local = new();

    private readonly DataScope? _previous = Local.Value;
    private readonly string? _repoPath;
    private readonly PrivacyRules _rules;
    private readonly Func<DataSent, Task>? _record;
    private readonly List<DataSent> _sent = [];

    private DataScope(string? repoPath, PrivacyRules rules, Func<DataSent, Task>? record) =>
        (_repoPath, _rules, _record) = (repoPath, rules, record);

    /// <param name="record">Told once of each provider and model that is about to receive content.</param>
    public static DataScope Enter(CapatazOptions options, string? repoPath, Func<DataSent, Task>? record = null)
    {
        var scope = new DataScope(repoPath, PrivacyRules.For(options, repoPath), record);
        Local.Value = scope;
        return scope;
    }

    /// <summary>The scope already entered for this repository goes on; without one, a new one is entered.</summary>
    public static DataScope? Ensure(CapatazOptions options, string? repoPath, Func<DataSent, Task>? record = null) =>
        Local.Value is { } current && string.Equals(current._repoPath, repoPath, StringComparison.OrdinalIgnoreCase)
            ? null : Enter(options, repoPath, record);

    public void Dispose() => Local.Value = _previous;

    /// <summary>Who received content so far; null when nobody did.</summary>
    public IReadOnlyList<DataSent>? Sent
    {
        get
        {
            lock (_sent)
                return _sent.Count == 0 ? null : [.. _sent];
        }
    }

    /// <summary>Why the provider may not receive the content of the current repository; null when it may.</summary>
    public static string? Refusal(string provider, string? model = null) => Local.Value?._rules.Refusal(provider, model, choosing: true);

    /// <summary>
    /// Which models of a provider may take the place of the one asked for, in a failover inside its client: a level met only by
    /// <c>provider/model</c> does not cover the others. It keeps the scope of now, for what runs outside of it.
    /// </summary>
    public static Func<string, bool> ModelFilter(string provider) =>
        Local.Value is { } scope ? model => scope._rules.Refusal(provider, model, choosing: false) is null : _ => true;

    /// <summary>The reason of a failure is a refusal of this rule.</summary>
    public static bool IsRefusal(string? reason) => reason?.Contains(RefusalStart, StringComparison.Ordinal) == true;

    /// <summary>
    /// The last check before a call that sends content to <paramref name="provider"/>: null when it may go on, now recorded,
    /// else why not. Without a scope the call is only safe while <paramref name="options"/> limits no repository.
    /// </summary>
    public static async Task<string?> PassAsync(CapatazOptions? options, string provider, string? model)
    {
        if (Local.Value is not { } scope)
            return options is not null && PrivacyRules.AnyIn(options)
                ? $"{RefusalStart}the call to '{provider}' does not say which repository it is for."
                : null;
        if (scope._rules.Refusal(provider, model, choosing: false) is { } refusal)
            return refusal;

        var sent = new DataSent(provider, string.IsNullOrWhiteSpace(model) ? null : model.Trim());
        lock (scope._sent)
        {
            if (scope._sent.Contains(sent))
                return null;
            scope._sent.Add(sent);
        }
        if (scope._record is { } record)
            await record(sent).ConfigureAwait(false);
        return null;
    }
}

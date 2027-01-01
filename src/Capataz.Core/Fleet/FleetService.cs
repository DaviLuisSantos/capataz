using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Fleet;

/// <summary>The data of the other installations as the screens see it: who they are and the statistics of each.</summary>
public sealed class FleetService(
    FleetStore store, IEventReader local, IStatsService stats, Installation installation, IOptions<CapatazOptions> options)
{
    /// <summary>Every installation, this one included.</summary>
    public const string All = "all";

    public Installation Installation => installation;

    /// <summary>
    /// The statistics of <paramref name="which"/>: null, empty or this installation for the local ones, <see cref="All"/>, or
    /// the id or the name of another. Null when there is none, or when the name is of more than one.
    /// </summary>
    public async Task<IStatsService?> StatsOfAsync(string? which, CancellationToken ct)
    {
        var asked = which?.Trim() ?? "";
        if (asked.Length == 0 || asked == installation.Id)
            return stats;
        if (string.Equals(asked, All, StringComparison.OrdinalIgnoreCase))
            return Over(new CombinedEventReader(local, store.Reader(null)));

        var others = await store.ListAsync(ct).ConfigureAwait(false);
        if (others.FirstOrDefault(i => i.Id == asked) is { } byId)
            return Over(store.Reader(byId.Id));
        var here = string.Equals(asked, installation.Name, StringComparison.OrdinalIgnoreCase);
        var named = others.Where(i => string.Equals(i.Name, asked, StringComparison.OrdinalIgnoreCase)).ToList();
        return (here, named.Count) switch
        {
            (true, 0) => stats,
            (false, 1) => Over(store.Reader(named[0].Id)),
            _ => null,
        };
    }

    private StatsService Over(IEventReader reader) => new(reader, options) { ReducedLog = true };
}

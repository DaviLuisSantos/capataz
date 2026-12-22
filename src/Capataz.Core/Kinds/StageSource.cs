using Capataz.Core.Config;

namespace Capataz.Core.Kinds;

/// <summary>The verification stages of a job of a kind, read from what its commit holds.</summary>
public interface IStageSource
{
    /// <param name="listFiles">Lists the paths of the commit, for the kinds whose stages depend on which files exist.</param>
    /// <param name="readFile">Reads a path relative to the repository at the commit; null when it does not exist.</param>
    Task<IReadOnlyList<CheckStage>> StagesAsync(KindDefinition kind, RepoConfig? repo,
        Func<string, CancellationToken, Task<string?>> readFile, CancellationToken ct,
        Func<CancellationToken, Task<IReadOnlyList<string>>>? listFiles = null);
}

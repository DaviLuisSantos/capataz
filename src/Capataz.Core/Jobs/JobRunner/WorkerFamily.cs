using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

/// <summary>Tells which model family a worker runs.</summary>
internal static class WorkerFamily
{
    /// <summary>
    /// The model family of a worker: the one its options name, else by the model it is configured to run, else its entry's.
    /// </summary>
    internal static string Of(string worker, IWorkerCatalog? catalog, CapatazOptions o) =>
        o.Workers.GetValueOrDefault(worker)?.ModelFamily is { Length: > 0 } family
            ? family
            : ModelFamilies.Of(catalog?.Get(worker) ?? WorkerDefaults.Resolve(worker, o), ConfiguredModel(worker, o));

    /// <summary>The model the options set for <paramref name="worker"/>; null when they set none.</summary>
    private static string? ConfiguredModel(string worker, CapatazOptions o) =>
        o.Workers.GetValueOrDefault(worker)?.Command?.Model
        ?? o.Antigravity.Profiles.GetValueOrDefault(worker)?.Model
        ?? o.AcpWorkers.GetValueOrDefault(worker)?.Model
        ?? (string.Equals(worker, "dsh", StringComparison.OrdinalIgnoreCase) ? o.Dsh.Model
            : string.Equals(worker, "claude", StringComparison.OrdinalIgnoreCase) ? o.ClaudeWorker.Model
            : string.Equals(worker, AnthropicOptions.ProviderName, StringComparison.OrdinalIgnoreCase) ? o.Anthropic.Model
            : string.Equals(worker, "opencode", StringComparison.OrdinalIgnoreCase) ? o.OpenCode.Models.FirstOrDefault()
            : string.Equals(worker, FreeHttpWorker.WorkerName, StringComparison.OrdinalIgnoreCase) ? o.FreeHttp.Models.FirstOrDefault()
            : null);
}

namespace Capataz.Core.Jobs;

/// <summary>
/// The workers of <see cref="RouterOptions.ComplexOnly"/>: Capataz never picks one by itself for a first run, and only a
/// task the router called complex may fall back, escalate or be repaired on one. What the request names is not affected.
/// </summary>
public static class ReservedWorkers
{
    public const string Complex = "complex";

    /// <summary>In the list, whatever the task.</summary>
    public static bool IsListed(string? worker, CapatazOptions options) =>
        !string.IsNullOrWhiteSpace(worker)
        && options.Router.ComplexOnly.Any(w => string.Equals(w?.Trim(), worker.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Out of reach for a task of this complexity; an unknown complexity counts as not complex.</summary>
    public static bool Blocks(string? worker, CapatazOptions options, string? complexity, bool forceClaude = false) =>
        IsListed(worker, options)
        && !string.Equals(complexity?.Trim(), Complex, StringComparison.OrdinalIgnoreCase)
        && !(forceClaude && string.Equals(worker?.Trim(), "claude", StringComparison.OrdinalIgnoreCase));
}

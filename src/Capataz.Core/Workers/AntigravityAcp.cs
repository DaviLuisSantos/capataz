namespace Capataz.Core.Workers;

/// <summary>
/// An Antigravity profile runs as an ACP worker over <c>agy acp</c>, the integration Google supports for third-party
/// apps. Capataz no longer wraps <c>agy -p</c> or reads <c>agy usage</c>, which Google does not support on consumer plans.
/// </summary>
public static class AntigravityAcp
{
    /// <summary>
    /// The ACP worker options of a profile: the shared executable with <c>acp</c>, the profile's model, and the shared
    /// pool setting.
    /// </summary>
    public static AcpWorkerOptions ToAcpOptions(AntigravityOptions options, AntigravityProfileOptions profile) => new()
    {
        Executable = options.Executable,
        Arguments = ["acp"],
        Model = string.IsNullOrWhiteSpace(profile.Model) ? null : profile.Model.Trim(),
        TimeoutSeconds = options.TimeoutSeconds > 0 ? options.TimeoutSeconds : null,
        Pooled = options.Pooled,
        IdleSeconds = options.IdleSeconds,
        CostRank = profile.CostRank ?? 50,
        CheapRepair = profile.CheapRepair ?? false,
        Description = profile.Description,
    };
}

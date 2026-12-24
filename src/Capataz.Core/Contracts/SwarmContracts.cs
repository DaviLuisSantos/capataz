namespace Capataz.Core.Contracts;

/// <summary>The values of <c>Capataz:Swarm:Mode</c> and of <see cref="CreateJobRequest.Swarm"/>.</summary>
public static class SwarmModes
{
    public const string Off = "off";
    public const string Auto = "auto";
    public const string On = "on";

    public static readonly IReadOnlyList<string> All = [Off, Auto, On];

    /// <summary>What is not one of them is off.</summary>
    public static string Normalize(string? mode) => All.FirstOrDefault(m => string.Equals(m, mode?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Off;
}

/// <summary>Why the subtasks of a job run at the same time or in sequence; recorded in the events, so they are not renamed.</summary>
public static class SwarmReasons
{
    public const string Split = "split";
    public const string FewSubtasks = "few_subtasks";
    public const string NoTests = "no_tests";
    public const string OneWorker = "one_worker";
    public const string LowSpeedup = "low_speedup";
}

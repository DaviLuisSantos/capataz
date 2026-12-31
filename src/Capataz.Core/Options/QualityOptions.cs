namespace Capataz.Core;

/// <summary>
/// A worker's diff that changes these files fails like a tampered test (the subtask or the integration goes to repair).
/// </summary>
public sealed class ProtectedFilesOptions
{
    /// <summary>
    /// CI configuration (<c>.github/workflows/**</c>, <c>.gitlab-ci.yml</c>, <c>.gitlab-ci/**</c>, <c>azure-pipelines*.yml</c>,
    /// <c>.circleci/**</c>, <c>Jenkinsfile</c>), unless the request explicitly mentions CI, workflows or pipelines.
    /// </summary>
    public bool Ci { get; set; } = true;

    /// <summary>
    /// A lockfile (package-lock.json, pnpm-lock.yaml, yarn.lock, packages.lock.json, poetry.lock, Cargo.lock, go.sum)
    /// changed when no manifest of its ecosystem changed in the same diff. Lockfiles written by the dependency sync are exempt.
    /// </summary>
    public bool Lockfiles { get; set; } = true;
}

public sealed class CriticOptions
{
    /// <summary>
    /// On by default since 10/12/2026: a hand review of 15 approved jobs found 1 wrong and 4 partial deliveries (tests
    /// green, a stated requirement weakened or missing), which only a review against the request catches.
    /// </summary>
    public bool Enabled { get; set; } = true;
    public string Provider { get; set; } = "codex";
    public string FallbackProvider { get; set; } = "claude";
    public string? Executable { get; set; }
    public string? Model { get; set; }
    public bool AutoRepairBlocking { get; set; } = false;
    public int TimeoutSeconds { get; set; } = 120;
    public int MaxDiffChars { get; set; } = 24000;

    /// <summary>Parts of a large diff the critic reviews at once.</summary>
    public int MaxParallelParts { get; set; } = 3;
}

/// <summary>The golden set (<c>capataz golden</c>): fixed real tasks run now and then to catch quality regressions.</summary>
public sealed class GoldenOptions
{
    /// <summary>Approval drop (in percentage points, against the previous run) from which <c>golden report</c> alerts.</summary>
    public double AlertDropPoints { get; set; } = 10;
}

public sealed class RepairOptions
{
    public int Rung1Attempts { get; set; } = 1;
    public int Rung2Attempts { get; set; } = 1;

    /// <summary>Extra worker rounds in the live worktree of a subtask that does not compile, before the repair ladder; 0 = none.</summary>
    public int WarmAttempts { get; set; } = 2;

    /// <summary>Compiles a subtask in its live worktree to decide on a warm repair round.</summary>
    public bool WarmCompileCheck { get; set; } = true;

    /// <summary>Gives the worker of a code subtask a tool that compiles what it changed, while it still edits.</summary>
    public bool WorkerCompileTool { get; set; } = true;

    public int MaxClaudeCalls { get; set; } = 2;
    public string? Rung1Worker { get; set; }
    public bool CrossModelRung1 { get; set; } = true;
    public bool CleanCrossFamilyReset { get; set; } = true;
    public string ClaudeRung1Model { get; set; } = "sonnet";
    public string ClaudeRung1Effort { get; set; } = "low";
    public string ClaudeRung2Model { get; set; } = "opus";
    public string ClaudeRung2Effort { get; set; } = "high";

    /// <summary>
    /// Decide the repair attempts from the recent repairs: a worker that credibly fails after the trigger at hand is not
    /// tried again (rung 1 goes to another worker, rung 2 is skipped), and the cross-model worker is the one with the
    /// lowest cost per working repair instead of the lowest <c>CostRank</c>.
    /// </summary>
    public bool ByCostPerSuccess { get; set; } = true;

    /// <summary>Days of repairs looked at; older ones are forgotten, so a worker left out is tried again in time.</summary>
    public int HistoryDays { get; set; } = 30;

    /// <summary>Repairs of a worker after a trigger needed before it can be left out.</summary>
    public int MinRunsToJudge { get; set; } = 4;

    /// <summary>Half-life, in days, of the weight of a repair in the history.</summary>
    public double HalfLifeDays { get; set; } = 7;

    /// <summary>Days after which a worker that credibly fails is tried again.</summary>
    public double RetestAfterDays { get; set; } = 3;

    /// <summary>
    /// What solving the failure by hand is worth to you, in US$. An attempt whose expected cost per working repair is
    /// above it is not made. 0 = no such limit.
    /// </summary>
    public double HandCostUsd { get; set; }

    /// <summary>
    /// The cost, in US$, of the time a rung-1 attempt wastes when it fails. With <see cref="HandCostUsd"/> and a repair
    /// history, rung 1 is skipped when going straight to the escalation is worth more:
    /// <c>P2·V − C2 &gt; P1·V − C1 + (1 − P1)·(P2·V − C2 − DelayCostUsd)</c>, V being <see cref="HandCostUsd"/>, P the
    /// chances from the history and C the costs per attempt.
    /// </summary>
    public double DelayCostUsd { get; set; } = 0.02;

    /// <summary>
    /// When the repairs of a subtask run out (the escalation failed too), race two workers of different model families
    /// on it, in parallel, and keep the one whose work passes the verification (the smaller diff when both do).
    /// </summary>
    public bool RaceAfterRung2 { get; set; }

    /// <summary>
    /// When a subtask of a code job fails for good and it ran out of time or steps, or has three files or more, ask a lead to
    /// split it into two or three smaller ones that take its place, also without <see cref="SwarmOptions.Mode"/>. Counts in
    /// <see cref="SwarmOptions.MaxAmendments"/>.
    /// </summary>
    public bool ShrinkOnFailure { get; set; } = true;

    public int JobVerifyTimeoutSeconds { get; set; } = 900;

    /// <summary>
    /// Before any model repairs a failed build or test, run the repository's fix command (<c>fixCommand</c> in
    /// <c>.capataz.json</c>: a formatter, a linter with autofix) and verify again. What it changed is kept only when the
    /// verification then passes.
    /// </summary>
    public bool DeterministicFix { get; set; } = true;

    /// <summary>
    /// Without a <c>fixCommand</c>, a .NET repository (one solution or one project at its root) gets
    /// <c>dotnet format</c> over the C# files the work changed.
    /// </summary>
    public bool AutoDetectFix { get; set; } = true;

    public int FixTimeoutSeconds { get; set; } = 300;
    public int OutputTailLines { get; set; } = 60;

    /// <summary>
    /// In repair of an integration test failure, first run only the failed tests extracted from the previous output;
    /// only run the broader command if they pass.
    /// </summary>
    public bool FailFastRepair { get; set; } = true;
}

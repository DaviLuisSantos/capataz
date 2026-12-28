namespace Capataz.Core;

/// <summary>The wait of a job created with <c>deferrable</c>.</summary>
public sealed class AdmissionOptions
{
    /// <summary>Seconds between two looks at the quotas and at the running jobs.</summary>
    public int PollSeconds { get; set; } = 120;

    /// <summary>A deferred job that waited this long runs as soon as no other job is running. 0 = it waits for idle quota forever.</summary>
    public double MaxWaitHours { get; set; } = 24;
}

public sealed class RaceOptions
{
    public int MaxContestants { get; set; } = 3;
    public bool UseCritic { get; set; } = true;

    /// <summary>Diffs whose size differs by up to this fraction count as a tie.</summary>
    public double TieTolerance { get; set; } = 0.2;

    public bool ReproPerCandidate { get; set; } = true;
}

/// <summary>
/// Duel mode: with idle subscription quota (quota that would be lost at the reset), a share of the plain changes runs as a
/// two-way race between the chosen worker and an idle-quota worker of another model family. The arbiter's verdict is
/// recorded as a pairwise comparison (<c>duel.recorded</c>), from which Bradley-Terry scores are fitted and fed to the
/// bandit as a prior. Off by default.
/// </summary>
public sealed class DuelOptions
{
    public bool Enabled { get; set; }

    /// <summary>Share (0..1) of the eligible jobs that become a duel.</summary>
    public double Rate { get; set; } = 0.1;

    /// <summary>Fewer recorded duels than this and the scores are not given to the bandit.</summary>
    public int MinDuels { get; set; } = 20;

    /// <summary>
    /// Weight of the scores in the bandit, in pseudo-observations per arm (0 = never used): a worker with score s counts as
    /// <c>PriorStrength</c> runs of which a share s/(s+1) succeeded, s being relative to the geometric mean of the workers.
    /// </summary>
    public double PriorStrength { get; set; } = 4;

    /// <summary>Virtual games each worker plays, half won, against an average worker (keeps the scores finite).</summary>
    public double Smoothing { get; set; } = 1;
}

public sealed class ScoutOptions
{
    public bool Enabled { get; set; } = false;

    /// <summary>Null = the cheapest read-only worker of the policy.</summary>
    public string? Worker { get; set; } = null;

    public int TimeoutSeconds { get; set; } = 180;
    public int MaxHandoffChars { get; set; } = 4000;
}

public sealed class WaveReviewOptions
{
    public bool Enabled { get; set; } = false;
    public int MinSubtasks { get; set; } = 2;
}

public sealed class ReproOptions
{
    /// <summary>auto or off.</summary>
    public string Mode { get; set; } = "auto";
    public bool HoldOnCompileError { get; set; } = false;
}

/// <summary>For a job that asks for tests: break the code they cover and see whether they notice. It never fails the job.</summary>
public sealed class TestStrengthOptions
{
    public bool Enabled { get; set; } = false;

    /// <summary>Breaks tried, one test run each.</summary>
    public int MaxMutants { get; set; } = 5;

    /// <summary>Time limit of the whole check; what was measured until then is kept. 0 = no limit.</summary>
    public int TimeoutSeconds { get; set; } = 300;
}

/// <summary>
/// Workers only edit files, so nobody would update a lockfile after a manifest change. After the worker's commit, for
/// each changed manifest that has the rule's lockfile next to it, the backend runs the rule's command in that folder
/// and commits the result before verification.
/// </summary>
public sealed class DependencySyncOptions
{
    public bool Enabled { get; set; } = true;

    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>Null = <see cref="DefaultRules"/>. Configured rules replace the defaults (they are not appended).</summary>
    public List<DependencySyncRule>? Rules { get; set; }

    public static IReadOnlyList<DependencySyncRule> DefaultRules { get; } =
    [
        new() { Manifest = "package.json", Lockfile = "package-lock.json", Command = "npm install --package-lock-only --ignore-scripts --no-audit --no-fund" },
        new() { Manifest = "package.json", Lockfile = "pnpm-lock.yaml", Command = "pnpm install --lockfile-only --ignore-scripts" },
    ];

    public IReadOnlyList<DependencySyncRule> EffectiveRules => Rules ?? DefaultRules;
}

public sealed class DependencySyncRule
{
    /// <summary>File name of the manifest (matched in any folder).</summary>
    public string Manifest { get; set; } = "";

    /// <summary>The rule applies only when this file exists next to the manifest.</summary>
    public string Lockfile { get; set; } = "";

    /// <summary>Shell command run in the manifest's folder.</summary>
    public string Command { get; set; } = "";
}

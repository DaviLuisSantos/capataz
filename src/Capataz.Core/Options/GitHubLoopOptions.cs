namespace Capataz.Core;

/// <summary>Pull requests and issues followed on GitHub.</summary>
public sealed class GitHubLoopOptions
{
    /// <summary>Follows the pull requests and issues of the listed repositories; off by default.</summary>
    public bool Enabled { get; set; }

    /// <summary>Seconds between two readings of GitHub.</summary>
    public int PollIntervalSeconds { get; set; } = 300;

    /// <summary>Most correction rounds of one pull request.</summary>
    public int MaxRounds { get; set; } = 3;

    /// <summary>Labels that make an issue be picked up.</summary>
    public List<string> WatchLabels { get; set; } = [];

    /// <summary>Local paths of the repositories that are followed.</summary>
    public List<string> Repositories { get; set; } = [];

    /// <summary>Opens a pull request for the jobs the loop starts.</summary>
    public bool OpenPullRequests { get; set; }
}

namespace Capataz.Core;

/// <summary>The guide and the skills a repository keeps for agents.</summary>
public sealed class RepoStandardsOptions
{
    /// <summary>Reads the repository guide and skills into the prompts of the jobs; off by default.</summary>
    public bool Enabled { get; set; }

    /// <summary>Most characters of the repository guide put into a prompt.</summary>
    public int MaxGuideChars { get; set; } = 12000;

    /// <summary>Most skills of a repository listed in the catalog.</summary>
    public int MaxSkills { get; set; } = 40;

    /// <summary>Most characters read from the body of one skill.</summary>
    public int MaxSkillBodyChars { get; set; } = 20000;

    /// <summary>Most skills whose body is injected because the request matches them.</summary>
    public int MaxInjectedSkills { get; set; } = 2;
}

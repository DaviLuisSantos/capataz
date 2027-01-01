namespace Capataz.Core;

/// <summary>
/// Which providers the content of a repository may go to. The <c>privacy</c> section of <c>.capataz.json</c> adds to this:
/// a provider has to be allowed by both.
/// </summary>
public sealed class PrivacyOptions
{
    /// <summary>
    /// The level of the repositories not listed below: "any" (every provider), "no-training" (only providers that do not
    /// train models on what they receive) or "local" (only models that run on this machine).
    /// </summary>
    public string Default { get; set; } = "any";

    /// <summary>Repositories (full path, a folder that contains them, or folder name) whose content never leaves this machine.</summary>
    public List<string> LocalOnlyRepos { get; set; } = [];

    /// <summary>Repositories (full path, a folder that contains them, or folder name) that only go to providers that do not train on them.</summary>
    public List<string> NoTrainingRepos { get; set; } = [];

    /// <summary>
    /// Providers, or <c>provider/model</c>, you state do not train on your content, such as a subscription whose training
    /// setting you turned off. Wins over what Capataz knows of them.
    /// </summary>
    public List<string> NoTrainingProviders { get; set; } = [];

    /// <summary>Providers, or <c>provider/model</c>, you state run only on this machine, such as an ACP agent over a local model.</summary>
    public List<string> LocalProviders { get; set; } = [];
}

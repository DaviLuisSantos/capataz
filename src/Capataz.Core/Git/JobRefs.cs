namespace Capataz.Core.Git;

/// <summary>
/// Where the commits of a job are kept. Its branches (<c>capataz/job-…/…</c>, the name in events and answers) are refs
/// outside <c>refs/heads</c>: <c>git branch</c> does not list them, <c>git gc</c> keeps their commits, and the name still works
/// as a revision, since git looks under <c>refs/</c> before <c>refs/heads/</c>.
/// </summary>
internal static class JobRefs
{
    /// <summary>What the branches of a job start with; the branch of a task without a job is the user's, and stays a branch.</summary>
    internal const string Prefix = "capataz/job-";

    internal static bool IsInternal(string branch) => branch.StartsWith(Prefix, StringComparison.Ordinal);

    internal static string Of(string branch) => "refs/" + branch;

    internal static string Head(string branch) => "refs/heads/" + branch;

    internal static string Name(string internalRef) => internalRef["refs/".Length..];
}

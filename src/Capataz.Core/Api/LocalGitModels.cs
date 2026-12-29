namespace Capataz.Core.Api;

/// <summary>POST /local-git. Without <paramref name="Confirmation"/> it only shows what would be done.</summary>
/// <param name="Confirmation">The token of the preview the user agreed to.</param>
public sealed record LocalGitRequest(string RepoPath, string Prompt, string? Confirmation = null);

/// <param name="Code">One of <see cref="LocalGitBlocks"/>; the clients translate it.</param>
/// <param name="Detail">What the code is about: a branch, the operation in progress.</param>
public sealed record LocalGitBlocked(string Code, string Message, string? Detail = null);

/// <summary>What a local Git request would do (with <paramref name="Confirmation"/>), did, or why it cannot be done.</summary>
/// <param name="Matched">False: the text is not about local Git and goes on as a job.</param>
/// <param name="Staged">Only what is in the index is committed.</param>
/// <param name="Partial">The commit was made and the push failed.</param>
public sealed record LocalGitResult(
    string Branch, string[] Files, string? Remote, string[] Commits, string? Confirmation, string? Commit, bool Pushed, string? Partial,
    bool Staged = false, LocalGitBlocked? Blocked = null, bool Matched = true)
{
    public static LocalGitResult Refused(LocalGitBlocked blocked) => new("", [], null, [], null, null, false, null, Blocked: blocked);
}

/// <summary>Why a local Git request is not carried out. Nothing was changed.</summary>
public static class LocalGitBlocks
{
    public const string Mixed = "mixed";
    public const string NotLocal = "not_local";
    public const string UnknownFolder = "unknown_folder";
    public const string NotRepository = "not_repository";
    public const string NoCommits = "no_commits";
    public const string Detached = "detached";
    public const string InProgress = "in_progress";
    public const string Conflict = "conflict";
    public const string StagedAndLoose = "staged_and_loose";
    public const string NoUpstream = "no_upstream";
    public const string OtherUpstream = "other_upstream";
    public const string Behind = "behind";
    public const string Diverged = "diverged";
    public const string Changed = "changed";

    /// <summary>The refusal of a request that mixes local Git with other work, also where a job is created.</summary>
    public const string MixedMessage =
        "The request mixes a commit or push of your checkout with something else, so nothing was done. Send them apart: "
        + "the change as one request (a job commits its own work), and then \"commit all changes\", \"commit the staged changes\" or \"push\" alone.";

    public static LocalGitBlocked Of(string code, string? detail = null) => new(code, code switch
    {
        Mixed => MixedMessage,
        NotLocal => "Local Git requests are only accepted on the machine of the Capataz server.",
        UnknownFolder => "The folder is not one of the projects opened in Capataz.",
        NotRepository => "The folder is not the root of a git repository.",
        NoCommits => "The repository has no commit yet. Make the first one in a terminal.",
        Detached => "The checkout is on a detached HEAD, so a commit would belong to no branch. Switch to a branch first.",
        InProgress => $"A {detail} is in progress in the repository. Finish or abort it first.",
        Conflict => "The repository has files with unresolved conflicts. Resolve them first.",
        StagedAndLoose => "Part of the changes is staged and part is not. Ask for \"commit the staged changes\" to commit only the index, or stage or unstage the rest first.",
        NoUpstream => $"The branch {detail} has no upstream. Publish it once with: git push -u origin {detail}",
        OtherUpstream => $"The branch follows {detail}, and Capataz only pushes to the branch of the same name on origin.",
        Behind => $"{detail} has commits that are not in your branch. Update it first, for example with git pull.",
        Diverged => $"Your branch and {detail} have diverged: each has commits the other lacks. Rebase or merge first.",
        Changed => "The repository changed since the preview, or the confirmation expired. Ask again to see the current state.",
        _ => code,
    }, detail);
}

using System.Text.RegularExpressions;
using Capataz.Core.Artifacts;
using Capataz.Core.Events;
using Capataz.Core.Kinds;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Has the text a job delivers read against the request, for the kinds with a text rubric.</summary>
public sealed partial class TextReviewStep(ITextCritic critic, CheckStep checks, IKindRegistry kinds, IStageRunner runner, IEventStore store,
    IWorkspaceStore workspaces, DataPaths paths, IOptions<CapatazOptions> options)
    : ReviewStep<TextStarted, TextFinished>(checks, kinds, store, options)
{
    // The contract of a conversation from before it had a folder of its own, and the briefing a user keeps.
    private const string RootBrief = "BRIEF.md";
    private const int MaxSourceChars = 1_000_000;

    private const int MaxNames = 40;

    // A repair of what a reviewer found in the diff: its prompt says nothing of code.
    protected override RepairKind Repair => RepairKind.CriticFeedback;

    protected override string FailureDetail => "text review findings could not be repaired";

    protected override bool KeepsUnrepaired => true;

    protected override string ReviewName => "text review";

    protected override (string Started, string Finished) EventNames => (JobEventTypes.TextStarted, JobEventTypes.TextFinished);

    protected override string NobodyReason => options.Value.TextCritic.Enabled ? TextCritic.NoProvider : "the text critic is disabled";

    protected override string? RubricOf(KindDefinition kind) => kind.TextRubric;

    protected override (string Provider, string? Model)? Choose() => critic.Choose();

    protected override TextStarted Started(string provider, string? model, string commit) => new(provider, model, commit);

    protected override TextFinished Skipped(string commit, string reason) => new(null, reason, true, commit);

    protected override TextFinished Cancelled(string commit) => Skipped(commit, "cancelled");

    protected override CriticReview? ReviewOf(TextFinished finished) => finished.Review;

    protected override TextFinished Restated(TextFinished finished) => finished with
    {
        Review = finished.Review is { } review ? review with { DurationMs = 0, Tokens = null, CostUsd = null } : null,
        Unused = null,
    };

    protected override string Format(CriticFinding finding) =>
        $"[{finding.Criterion}] {(finding.File.Length > 0 ? finding.File + ": " : "")}{finding.Message}";

    protected override async Task<TextFinished> ReviewAsync(JobDelivery delivery, string commit, KindDefinition kind,
        IReadOnlyList<CheckFinished> stages, CancellationToken ct)
    {
        var job = delivery.Job;
        var (changed, _, users) = await runner.JobChangesAsync(job, commit, ct).ConfigureAwait(false);
        var files = new List<ReviewedText>();
        var unread = new List<string>();
        var delivered = StrayFiles.Delivered(changed, users, kind,
            await RequestText.ReadAsync(store, workspaces, delivery.JobId, job, ct).ConfigureAwait(false), job.RepoPath, ArtifactRoles.Final);
        foreach (var path in delivered)
        {
            if (await runner.ReadFileAsync(job.RepoPath, commit, path, ct).ConfigureAwait(false) is not { } content
                || content.Contains('\0'))
                unread.Add(path);
            else
                files.Add(new ReviewedText(path, content));
        }
        if (files.Count == 0)
            return unread.Count == 0 ? Skipped(commit, "no text to review")
                : Skipped(commit, $"no text to review, could not be read as text: {Names(unread)}") with { Unread = unread };

        var contract = await ContractAsync(job.RepoPath, commit, ct).ConfigureAwait(false);
        var sent = (await store.ReadJobAsync(delivery.JobId, 0, ct).ConfigureAwait(false))
            .Where(e => e.Type == JobEventTypes.SubtaskSteered)
            .Select(e => e.GetPayload<SubtaskSteered>().Text)
            .ToList();
        var prompt = sent.Count == 0 ? delivery.OriginalPrompt
            : $"{delivery.OriginalPrompt}\n\n## Sent later, while the work was being done\n{string.Join("\n\n", sent)}";
        List<string> unseen = [.. unread.Select(path => $"{path} (delivered, but it could not be read as text)")];
        var sources = await SourcesAsync(job, unseen, ct).ConfigureAwait(false);

        var verdict = await critic.ReviewAsync(new TextRequest(prompt, contract, kind.TextRubric!, files, sources, unseen,
            OldContract: contract is not null && !changed.Contains(contract.Name)), ct).ConfigureAwait(false);
        if (verdict.Review is not { } review)
            return Skipped(commit, verdict.Skipped ?? "the text critic gave no review") with { Unused = verdict.Unused };

        // The approval of a model alone verifies nothing: the structure and the facts have to have been checked too.
        var approved = review.Approved && review.Findings.All(f => f.Severity != "blocking");
        // Neither does the approval of what was not read: rows left out of the middle of a table are more of the same, prose is not.
        var partial = unread.Count > 0 || (verdict.Cut ?? []).Any(name => !IsData(name));
        return new TextFinished(review, null, !approved || partial || !Checked(stages), commit, verdict.Cut, partial,
            unread.Count > 0 ? unread : null, verdict.Unused, Misplaced(stages));
    }

    private async Task<ReviewedText?> ContractAsync(string repo, string commit, CancellationToken ct)
    {
        foreach (var path in (string[])[GeneralKind.ContractFile, RootBrief])
        {
            var content = await runner.ReadFileAsync(repo, commit, path, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(content))
                return new ReviewedText(path, content);
        }
        return null;
    }

    /// <summary>What the outputs stage let through where it is; null when nothing was.</summary>
    private static IReadOnlyList<string>? Misplaced(IReadOnlyList<CheckFinished> stages) =>
        stages.FirstOrDefault(s => s.Stage == CheckStage.Outputs.Id) is { Passed: false } outputs
        && outputs.Findings.Where(f => f.Rule == StrayFiles.Rule && f.File is not null).Select(f => f.File!).ToList() is { Count: > 0 } files
            ? files : null;

    private static bool IsData(string name) => Path.GetExtension(name).ToLowerInvariant() is ".csv" or ".tsv" or ".json";

    /// <summary>The checks of the text passed and read all of it; the one of the facts may also have been turned off.</summary>
    private bool Checked(IReadOnlyList<CheckFinished> stages)
    {
        var facts = stages.FirstOrDefault(s => s.Stage == CheckStage.Facts.Id);
        return stages.Any(s => s.Stage == CheckStage.Outputs.Id && s.Passed)
            && (facts is null
                ? !options.Value.Checks.FactualAudit.Enabled
                : facts.Passed && facts.Findings.All(f => f.Rule != FactualAudit.NotAuditedRule));
    }

    /// <summary>What the workers were given besides the request; what cannot be shown is added to <paramref name="unseen"/>.</summary>
    private async Task<IReadOnlyList<ReviewedText>> SourcesAsync(JobCreated job, List<string> unseen, CancellationToken ct)
    {
        var sources = new List<ReviewedText>();
        if (options.Value.Lead.WebResearch && GeminiWebResearcher.NeedsExternalResearch(job.Prompt))
            unseen.Add("the web research made before the plan");

        if (!string.IsNullOrWhiteSpace(job.WorkspaceId)
            && await workspaces.GetAsync(job.WorkspaceId, ct).ConfigureAwait(false) is { } workspace)
        {
            if (!string.IsNullOrWhiteSpace(workspace.Workspace.Instructions))
                sources.Add(new ReviewedText("project instructions", workspace.Workspace.Instructions));
            // One at a time: each is cut on its own.
            var bare = workspace.Workspace with { Instructions = null };
            foreach (var item in workspace.ContextItems)
            {
                if (item.Kind == WorkspaceContextKinds.File && WorkspaceFileStore.IsBinaryName(item.Value))
                {
                    unseen.Add($"the attachment {item.Label}");
                    continue;
                }
                var built = await WorkspaceContextBuilder.BuildWithReportAsync(new WorkspaceDetail(bare, [item]), job.RepoPath,
                    MaxSourceChars + 1000, MaxSourceChars, WorkspaceAttachments.FilesRoot(paths, job.WorkspaceId), ct).ConfigureAwait(false);
                if (built.Text is { } text && built.Items.All(i => !i.Missing && !i.Overflow))
                    sources.Add(new ReviewedText(item.Label, text));
                else
                    unseen.Add($"the attachment {item.Label}");
            }
        }

        // Only the ones the request names are sent, by themselves or by their folder. The others may be anything the user keeps in the folder, and most have nothing to
        // do with the request.
        var folder = Visible(await runner.ListFilesAsync(job.RepoPath, job.BaseCommit, ct).ConfigureAwait(false));
        foreach (var path in NamedIn(job.Prompt, folder).Union(InNamedFolders(job.Prompt, folder)).Take(MaxNames).ToList())
        {
            if (WorkspaceFileStore.IsBinaryName(path)
                || await runner.ReadFileAsync(job.RepoPath, job.BaseCommit, path, ct).ConfigureAwait(false) is not { Length: <= MaxSourceChars } content
                || content.Contains('\0'))
                continue;
            sources.Add(new ReviewedText($"{path} (as it was before the job)", SecretMask.Apply(content)!));
            folder.Remove(path);
        }
        if (folder.Count > 0)
            unseen.Add($"the files of the folder: {Names(folder)}");
        return sources;
    }

    /// <summary>
    /// The files the request names, by their path or by a name only one of them has. A name with no extension and no folder is also a
    /// common word, and one that looks like a password file is never sent: it is only named.
    /// </summary>
    private static List<string> NamedIn(string prompt, IReadOnlyList<string> files)
    {
        var text = prompt.Replace('\\', '/');
        var single = files.GroupBy(f => f[(f.LastIndexOf('/') + 1)..], StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1 && Path.HasExtension(g.Key))
            .ToDictionary(g => g.First(), g => g.Key, StringComparer.Ordinal);
        return [.. files.Where(f => !SecretName().IsMatch(f) && (f.Contains('/') || Path.HasExtension(f))
            && (Has(f) || (single.TryGetValue(f, out var name) && Has(name))))];

        bool Has(string name)
        {
            for (var i = text.IndexOf(name, StringComparison.OrdinalIgnoreCase); i >= 0; i = text.IndexOf(name, i + 1, StringComparison.OrdinalIgnoreCase))
            {
                if ((i == 0 || !IsWord(text[i - 1])) && (i + name.Length == text.Length || !IsWord(text[i + name.Length])))
                    return true;
            }
            return false;
        }

        static bool IsWord(char c) => char.IsLetterOrDigit(c) || c is '_' or '-';
    }

    /// <summary>
    /// The files in the folders the request names with a slash at the end ("atas/"), and in the folders inside them, without the ones that
    /// look like a password file. The name is the path from the root: "atas/" says nothing of "old/atas/".
    /// </summary>
    private static IEnumerable<string> InNamedFolders(string prompt, IReadOnlyList<string> files)
    {
        var text = prompt.Replace('\\', '/');
        var named = files.SelectMany(Parents).Distinct(StringComparer.Ordinal).Where(Has).ToHashSet(StringComparer.Ordinal);
        return files.Where(f => !SecretName().IsMatch(f) && Parents(f).Any(named.Contains));

        static IEnumerable<string> Parents(string file)
        {
            for (var i = file.IndexOf('/'); i >= 0; i = file.IndexOf('/', i + 1))
                yield return file[..(i + 1)];
        }

        // Followed by a name or a pattern ("atas/maio.md", "atas/*.csv"), the folder is not what is asked for.
        bool Has(string folder) => text.Contains(folder, StringComparison.OrdinalIgnoreCase)
            && Regex.IsMatch(text, $@"(?<![\w./-])(?:\./)?{Regex.Escape(folder)}(?![\w*/{{-]|\.\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    [GeneratedRegex(@"secret|segredo|senha|passw(?:or)?d|credenc|credential|token|api[-_ ]?key|private[-_ ]?key|id_(?:rsa|dsa|ecdsa|ed25519)|\.env(?:\.|$)"
        + @"|\.(?:pem|key|pfx|p12|kdbx?|jks|keystore|ppk)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretName();

    internal static List<string> Visible(IEnumerable<string> files) => [.. files.Where(f => !f.StartsWith('.') && !f.Contains("/."))];

    internal static string Names(IReadOnlyList<string> files) =>
        string.Join(", ", files.Take(MaxNames)) + (files.Count > MaxNames ? $" and {files.Count - MaxNames} more" : "");
}

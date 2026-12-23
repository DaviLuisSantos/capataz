using System.Diagnostics;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Kinds;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>
/// Gathers what a job wrote and what it was given for <see cref="FactualAudit"/>. The sources are the request with its issues,
/// what a person told a running worker, the earlier conversation, the workspace's context and the repository before the job;
/// never a file of the job itself.
/// </summary>
public sealed class FactualAuditStep(IStageRunner runner, IEventStore store, IWorkspaceStore workspaces, DataPaths paths,
    IOptions<CapatazOptions> options)
{
    private const int MaxFileChars = 1_000_000;
    private const int MaxWorkspaceChars = 4_000_000;

    /// <summary>What was said of where the delivery goes (<see cref="RequestText"/>).</summary>
    internal Task<string> RequestAsync(string jobId, JobCreated job, CancellationToken ct) => RequestText.ReadAsync(store, workspaces, jobId, job, ct);

    /// <summary>An audit that cannot be done does not pass, and says so in a warning; it never blocks.</summary>
    public async Task<CheckFinished> RunAsync(string jobId, JobCreated job, CheckStage stage, string commit,
        KindDefinition kind, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        bool ran;
        IReadOnlyList<CheckFinding> findings;
        try
        {
            findings = await AuditAsync(jobId, job, commit, kind, ct).ConfigureAwait(false);
            ran = true;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            findings = [new CheckFinding("warning", "audit_unavailable", $"The facts of this delivery were not checked: {e.Message}")];
            ran = false;
        }
        ct.ThrowIfCancellationRequested();

        var passed = ran && findings.All(f => f.Severity != "blocking");
        return new CheckFinished(stage.Id, passed, passed ? 0 : 1, false, clock.ElapsedMilliseconds, findings, []);
    }

    private async Task<IReadOnlyList<CheckFinding>> AuditAsync(string jobId, JobCreated job, string commit,
        KindDefinition kind, CancellationToken ct)
    {
        var texts = new List<AuditedText>();
        var notes = new List<CheckFinding>();
        // Where the workers write the outputs, those are the delivery, whatever their names; a part or a note is not.
        var committed = JobKinds.CommitsOutputs(kind.Name);
        var (changed, _, users) = committed ? await runner.JobChangesAsync(job, commit, ct).ConfigureAwait(false)
            : new JobChanges(await runner.ChangedFilesAsync(job.RepoPath, job.BaseCommit, commit, ct).ConfigureAwait(false), [], []);
        var delivered = committed
            ? StrayFiles.Delivered(changed, users, kind,
                await RequestAsync(jobId, job, ct).ConfigureAwait(false), job.RepoPath)
            : changed.Where(p => FactualAudit.Audits(p, kind.ContractFiles));
        foreach (var path in delivered)
        {
            if (await runner.ReadFileAsync(job.RepoPath, commit, path, ct).ConfigureAwait(false) is not { } content
                || (committed && content.Contains('\0')))
                continue;
            if (content.Length <= MaxFileChars)
                texts.Add(new AuditedText(path, content));
            else
                notes.Add(new CheckFinding("note", FactualAudit.NotAuditedRule, $"{path} is too large: its facts were not checked.", path));
        }
        if (texts.Count == 0)
            return [.. notes, new CheckFinding("note", "nothing_audited", "This job changed no text that could be checked for facts.")];

        var corpus = await CorpusAsync(jobId, job, ct).ConfigureAwait(false);
        return [.. FactualAudit.Run(texts, corpus, options.Value.Checks.FactualAudit, ct), .. notes];
    }

    private async Task<FactCorpus> CorpusAsync(string jobId, JobCreated job, CancellationToken ct)
    {
        var given = new List<string> { JobPrompts.WithIssues(job).Prompt };
        var unread = new List<string>();

        var events = await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false);
        given.AddRange(events
            .Where(e => e.Type == JobEventTypes.SubtaskSteered)
            .Select(e => e.GetPayload<SubtaskSteered>().Text));
        var request = given.ToList();

        // Whole: what was cut from the context of the worker was still said by somebody.
        if (await ConversationBuilder.BuildAsync(store, job.ContinuesFrom, int.MaxValue, ct).ConfigureAwait(false) is { } conversation)
        {
            given.Add(conversation.Text);
            request.AddRange(conversation.Requests);
        }

        // What it found went to the lead and is not kept.
        if (events.Any(e => e.Type == JobEventTypes.PlanCreated && e.GetPayload<PlanCreated>().WebResearch == true))
            unread.Add("the web research of the lead");

        if (!string.IsNullOrWhiteSpace(job.WorkspaceId)
            && await workspaces.GetAsync(job.WorkspaceId, ct).ConfigureAwait(false) is { } workspace)
        {
            var context = await WorkspaceContextBuilder.BuildWithReportAsync(workspace, job.RepoPath, MaxWorkspaceChars, MaxFileChars,
                WorkspaceAttachments.FilesRoot(paths, job.WorkspaceId), ct).ConfigureAwait(false);
            if (context.Text is { } text)
                given.Add(text);
            if (context.InstructionsTruncated || context.Items.Any(i => i.Truncated || i.Overflow))
                unread.Add("part of the attachments, for their size");
            // A worker can open a PDF, see a business card or hear a recording; this check cannot.
            unread.AddRange(workspace.ContextItems
                .Where(i => i.Kind == WorkspaceContextKinds.File && MayHoldText(i.Value))
                .Select(i => $"the attachment {i.Label}"));
        }

        var repository = await runner.ReadTextsAsync(job.RepoPath, job.BaseCommit, ct).ConfigureAwait(false);
        given.Add(repository.Text);
        if (repository.LeftOut > 0)
            unread.Add($"{repository.LeftOut} text file(s) of the repository, for their size");

        // Not the images: a logo is in nearly every repository, and nothing would block.
        if (repository.Documents > 0)
            unread.Add($"{repository.Documents} PDF or Office file(s) of the repository");

        return new FactCorpus(given, unread.Count == 0 ? null : string.Join("; ", unread)) { Request = request };
    }

    private static bool MayHoldText(string name) => VerifierStageRunner.IsDocument(name)
        || (WorkspaceFileStore.IsBinaryName(name) && Path.GetExtension(name).ToLowerInvariant() is not (".ttf" or ".otf" or ".woff2"));
}

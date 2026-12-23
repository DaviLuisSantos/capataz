using Capataz.Core.Events;
using Capataz.Core.Persistence;
using Capataz.Core.Workspaces;

namespace Capataz.Core.Jobs;

/// <summary>Where a person may have said what is to be delivered, and where.</summary>
internal static class RequestText
{
    /// <summary>The request with its issues, what was sent to a running worker, the earlier requests and the instructions of the project.</summary>
    public static async Task<string> ReadAsync(IEventStore store, IWorkspaceStore workspaces, string jobId, JobCreated job, CancellationToken ct)
    {
        var said = new List<string> { JobPrompts.WithIssues(job).Prompt };
        said.AddRange((await store.ReadJobAsync(jobId, 0, ct).ConfigureAwait(false))
            .Where(e => e.Type == JobEventTypes.SubtaskSteered)
            .Select(e => e.GetPayload<SubtaskSteered>().Text));
        if (await ConversationBuilder.BuildAsync(store, job.ContinuesFrom, int.MaxValue, ct).ConfigureAwait(false) is { } conversation)
            said.AddRange(conversation.Requests);
        if (!string.IsNullOrWhiteSpace(job.WorkspaceId)
            && await workspaces.GetAsync(job.WorkspaceId, ct).ConfigureAwait(false) is { Workspace.Instructions: { } instructions })
            said.Add(instructions);
        return string.Join("\n\n", said);
    }
}

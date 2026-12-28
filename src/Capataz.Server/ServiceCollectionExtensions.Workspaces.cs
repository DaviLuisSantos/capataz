using Capataz.Core;
using Capataz.Core.Approvals;
using Capataz.Core.Budget;
using Capataz.Core.Config;
using Capataz.Core.Stats;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Memory;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Projects;
using Capataz.Core.Routing;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
namespace Capataz.Server;

public static partial class ServiceCollectionExtensions
{
    /// <summary>Projects, workspaces, threads and repository memory.</summary>
    private static void AddWorkspaces(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IRepoMemoryStore, SqliteRepoMemoryStore>();
        // The stores are only IAsyncDisposable: the host disposes the container asynchronously.
        services.AddSingleton<IEpisodeStore, SqliteEpisodeStore>();
        services.AddSingleton<IMemorySearch, SqliteMemorySearch>();
        services.AddSingleton<MemoryFeedbackCollector>();
        services.AddSingleton<MemoryRecall>();
        services.AddSingleton<ProjectBoard>();
        services.AddSingleton<MemoryEvaluator>();
        services.AddSingleton<IWorkspaceStore, SqliteWorkspaceStore>();
        services.AddSingleton<IThreadMetadataStore, SqliteThreadMetadataStore>();
        services.AddSingleton<WorkspaceFileStore>();
        services.AddSingleton<WorkspaceInstructionsSynthesizer>();
        services.AddSingleton<ThreadTitleGenerator>();
        services.AddSingleton<RepoMemoryConsolidator>();
        services.AddSingleton(new IssueReader());
        services.AddSingleton(sp => new RemoteChecker(sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IRemoteChecker>(sp => sp.GetRequiredService<RemoteChecker>());
        services.AddSingleton<ProjectStore>();
        services.AddSingleton(FolderPickers.Create());
    }
}

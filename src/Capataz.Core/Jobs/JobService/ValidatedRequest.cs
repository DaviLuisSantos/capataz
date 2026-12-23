using Capataz.Core.Orchestration;

namespace Capataz.Core.Jobs;

/// <summary>What the fast validation of a request resolved; the preparation goes on from it.</summary>
    internal sealed record ValidatedRequest(
        CreateJobRequest Request,
        CapatazOptions Settings,
        bool PlanOnly,
        int? Race,
        JobState? Previous,
        IReadOnlyList<string>? Given,
        IReadOnlyList<string> Allowed,
        string RepoRoot,
        string BaseRef,
        string BaseCommit,
        string? WorkspaceId = null,
        bool Chat = false,
        string? WorkspaceDefaultModel = null,
        bool WorkersFromWorkspaceDefault = false,
        bool FolderChanged = false,
        bool FromCheckout = false,
        JobOrigin? Origin = null,
        IReadOnlyList<string>? McpServers = null,
        string Kind = JobKinds.Code,
        // BaseCommit stays "" until the folder is adopted.
        bool AdoptFolder = false,
        // See JobCreated.TestBase.
        string? TestBase = null,
        IReadOnlyList<string>? TestsMayChange = null);

using Capataz.Core.Contracts;
using Capataz.Core.Workspaces;

namespace Capataz.Core.Memory;

public sealed record MemorySearchRequest(string RepoKey, string Text, DateTimeOffset Now, string? WorkspaceId = null,
    string MemoryMode = WorkspaceMemoryModes.Inherit, IReadOnlyList<string>? Files = null, IReadOnlyList<string>? Sources = null,
    int Max = 3, string? ExcludeJobId = null, DateTimeOffset? Before = null);

public interface IMemorySearch
{
    Task<IReadOnlyList<RetrievalResult>> SearchAsync(MemorySearchRequest request, CancellationToken ct);
}

using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Artifacts;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class JobKindFoldTests
{
    private const string Job = "job-kind";
    private static readonly DateTimeOffset T0 = UsageEnv.Utc(2026, 12, 22);

    private static TaskEvent E(long id, string type, object payload) =>
        new(id, Job, (int)id, type, T0.AddSeconds(id),
            JsonSerializer.SerializeToElement(payload, CapatazJson.Options), Job, null);

    private static TaskEvent Created() =>
        E(1, JobEventTypes.JobCreated, new JobCreated("C:/repo", "do it", null, null, ["dsh"], "HEAD", "abc", false));

    private static ArtifactStored File(string id, string name, int version) =>
        new(id, name, ArtifactRoles.Final, "video/mp4", 10, "00", version);

    [Fact]
    public void A_job_created_without_kind_folds_to_code()
    {
        var state = JobProjection.Fold([Created()], T0.AddSeconds(5));

        Assert.Equal(JobKinds.Code, state.Kind);
        Assert.Empty(state.Artifacts);
    }

    [Fact]
    public void Stored_artifacts_are_listed_and_a_pruned_one_leaves()
    {
        var state = JobProjection.Fold(
            [
                Created(),
                E(2, JobEventTypes.ArtifactStored, File("a1", "out.mp4", 1)),
                E(3, JobEventTypes.ArtifactStored, File("a2", "out.mp4", 2)),
                E(4, JobEventTypes.ArtifactPruned, new ArtifactPruned("a1", "expired")),
            ],
            T0.AddSeconds(5));

        Assert.Equal("a2", Assert.Single(state.Artifacts).Id);
    }

    [Fact]
    public void Normalize_maps_empty_to_code_and_unknown_is_not_known()
    {
        Assert.Equal(JobKinds.Code, JobKinds.Normalize(null));
        Assert.Equal(JobKinds.Code, JobKinds.Normalize(""));
        Assert.Equal(JobKinds.Motion, JobKinds.Normalize("Motion"));
        Assert.True(JobKinds.IsKnown(null));
        Assert.False(JobKinds.IsKnown("spreadsheet"));
    }
}

using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;
using System.Text.Json;
using Xunit;

namespace Capataz.Tests;

public class JobOriginTests
{
    [Fact]
    public void An_old_job_created_without_origin_deserializes_with_null_origin()
    {
        const string json = """
            {"repoPath":"r","prompt":"p","testCommand":null,"buildCommand":null,"allowedWorkers":["dsh"],
             "baseRef":"main","baseCommit":"abc","planOnly":false}
            """;

        var job = JsonSerializer.Deserialize<JobCreated>(json, CapatazJson.Options);

        Assert.NotNull(job);
        Assert.Null(job.Origin);
    }

    [Fact]
    public void JobCreated_with_origin_serializes_and_deserializes_correctly()
    {
        var origin = new JobOrigin("mcp", "claude-code", "session-123");
        var job = new JobCreated(
            "repo/path",
            "test prompt",
            null,
            null,
            ["dsh"],
            "main",
            "abc",
            false,
            Origin: origin);

        var json = JsonSerializer.Serialize(job, CapatazJson.Options);
        var deserialized = JsonSerializer.Deserialize<JobCreated>(json, CapatazJson.Options);

        Assert.NotNull(deserialized);
        Assert.NotNull(deserialized.Origin);
        Assert.Equal("mcp", deserialized.Origin.Channel);
        Assert.Equal("claude-code", deserialized.Origin.Client);
        Assert.Equal("session-123", deserialized.Origin.SessionId);
    }

    [Fact]
    public void JobCreated_with_partial_origin_deserializes_correctly()
    {
        var origin = new JobOrigin("api", Client: null, SessionId: null);
        var job = new JobCreated(
            "repo/path",
            "test prompt",
            null,
            null,
            ["dsh"],
            "main",
            "abc",
            false,
            Origin: origin);

        var json = JsonSerializer.Serialize(job, CapatazJson.Options);
        var deserialized = JsonSerializer.Deserialize<JobCreated>(json, CapatazJson.Options);

        Assert.NotNull(deserialized);
        Assert.NotNull(deserialized.Origin);
        Assert.Equal("api", deserialized.Origin.Channel);
        Assert.Null(deserialized.Origin.Client);
        Assert.Null(deserialized.Origin.SessionId);
    }

    [Fact]
    public void CreateJobRequest_with_origin_serializes_and_deserializes_correctly()
    {
        var origin = new JobOrigin("cli", "capataz-cli", "session-456");
        var request = new CreateJobRequest(
            "repo/path",
            "test prompt",
            null,
            null,
            ["dsh"],
            "main",
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            Origin: origin);

        var json = JsonSerializer.Serialize(request, CapatazJson.Options);
        var deserialized = JsonSerializer.Deserialize<CreateJobRequest>(json, CapatazJson.Options);

        Assert.NotNull(deserialized);
        Assert.NotNull(deserialized.Origin);
        Assert.Equal("cli", deserialized.Origin.Channel);
        Assert.Equal("capataz-cli", deserialized.Origin.Client);
        Assert.Equal("session-456", deserialized.Origin.SessionId);
    }

    [Fact]
    public void JobState_contains_origin_from_job_created()
    {
        var origin = new JobOrigin("mcp", "claude-code", "session-123");
        var created = new JobCreated(
            "repo/path",
            "test prompt",
            null,
            null,
            ["dsh"],
            "main",
            "abc",
            false,
            Origin: origin);

        var events = new List<TaskEvent>
        {
            new TaskEvent(1, "job-1", 1, JobEventTypes.JobCreated, DateTimeOffset.UtcNow, JsonSerializer.SerializeToElement(created, CapatazJson.Options))
        };

        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);

        Assert.NotNull(state.Origin);
        Assert.Equal("mcp", state.Origin.Channel);
        Assert.Equal("claude-code", state.Origin.Client);
        Assert.Equal("session-123", state.Origin.SessionId);
    }

    [Fact]
    public void JobState_without_origin_has_null_origin()
    {
        var created = new JobCreated(
            "repo/path",
            "test prompt",
            null,
            null,
            ["dsh"],
            "main",
            "abc",
            false,
            Origin: null);

        var events = new List<TaskEvent>
        {
            new TaskEvent(1, "job-1", 1, JobEventTypes.JobCreated, DateTimeOffset.UtcNow, JsonSerializer.SerializeToElement(created, CapatazJson.Options))
        };

        var state = JobProjection.Fold(events, DateTimeOffset.UtcNow);

        Assert.Null(state.Origin);
    }

    [Fact]
    public void JobAccepted_with_origin_serializes_and_deserializes_correctly()
    {
        var origin = new JobOrigin("api", "web-ui", "session-789");
        var request = new CreateJobRequest(
            "repo/path",
            "test prompt",
            null,
            null,
            ["dsh"],
            "main",
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            Origin: origin);

        var accepted = new JobAccepted(request);

        var json = JsonSerializer.Serialize(accepted, CapatazJson.Options);
        var deserialized = JsonSerializer.Deserialize<JobAccepted>(json, CapatazJson.Options);

        Assert.NotNull(deserialized);
        Assert.NotNull(deserialized.Request.Origin);
        Assert.Equal("api", deserialized.Request.Origin.Channel);
        Assert.Equal("web-ui", deserialized.Request.Origin.Client);
        Assert.Equal("session-789", deserialized.Request.Origin.SessionId);
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Server;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>A2A 1.0 (HTTP+JSON): how a job reads as a task, and the routes with the protocol off and on.</summary>
public class A2aEndpointsTests
{
    private static JobState Job(JobStatus status) => new()
    {
        Id = "j1", Status = status, RepoPath = "repo", Prompt = "do it", AllowedWorkers = [], BaseRef = "HEAD", BaseCommit = "abc",
        Tokens = new TokenUsage(0, 0, 0, 0, 0),
    };

    [Fact]
    public void Job_status_maps_to_the_task_state()
    {
        static string State(JobState job) => A2aEndpoints.ToTask(job).Status.State;

        Assert.Equal("TASK_STATE_SUBMITTED", State(Job(JobStatus.Preparing)));
        Assert.Equal("TASK_STATE_WORKING", State(Job(JobStatus.Planning)));
        Assert.Equal("TASK_STATE_WORKING", State(Job(JobStatus.Running)));
        Assert.Equal("TASK_STATE_INPUT_REQUIRED", State(Job(JobStatus.Planned)));
        Assert.Equal("TASK_STATE_COMPLETED", State(Job(JobStatus.Completed)));
        Assert.Equal("TASK_STATE_FAILED", State(Job(JobStatus.Failed)));
        Assert.Equal("TASK_STATE_CANCELED", State(Job(JobStatus.Cancelled)));

        var asking = A2aEndpoints.ToTask(Job(JobStatus.Running) with
        {
            PendingQuestions = [new WorkerQuestionAsked("q1", "s1", "Which database?")],
        });
        Assert.Equal("TASK_STATE_INPUT_REQUIRED", asking.Status.State);
        Assert.Equal("Which database?", asking.Status.Message!.Parts![0].Text);
    }

    [Fact]
    public void Completed_task_delivers_the_answer_or_the_summary_and_the_branch()
    {
        var answered = A2aEndpoints.ToTask(Job(JobStatus.Completed) with { Answer = "It is in Program.cs." });
        var changed = A2aEndpoints.ToTask(Job(JobStatus.Completed) with
        {
            Plan = new Plan([], "Added the flag."),
            IntegrationBranch = "capataz/j1",
        });

        Assert.Equal("It is in Program.cs.", answered.Artifacts![0].Parts[0].Text);
        Assert.Equal("Added the flag.\nBranch: capataz/j1", changed.Artifacts![0].Parts[0].Text);
        Assert.Null(A2aEndpoints.ToTask(Job(JobStatus.Running)).Artifacts);
    }

    [Fact]
    public async Task With_a2a_off_every_route_is_404()
    {
        using var factory = new CapatazFactory();
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/.well-known/agent-card.json")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/.well-known/agent.json")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/a2a/tasks/nao-existe")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/a2a/message:send", new { })).StatusCode);
    }

    [Fact]
    public async Task With_a2a_on_the_card_is_served_and_errors_follow_the_protocol()
    {
        using var factory = new CapatazFactory();
        factory.Settings["Capataz:A2A:Enabled"] = "true";
        using var client = factory.CreateClient();

        var card = await client.GetFromJsonAsync<JsonElement>("/.well-known/agent-card.json");
        Assert.Equal("Capataz", card.GetProperty("name").GetString());
        var face = card.GetProperty("supportedInterfaces")[0];
        Assert.Equal("http://localhost/a2a", face.GetProperty("url").GetString());
        Assert.Equal("1.0", face.GetProperty("protocolVersion").GetString());
        Assert.False(card.GetProperty("capabilities").GetProperty("streaming").GetBoolean());
        Assert.Equal(2, card.GetProperty("skills").GetArrayLength());
        Assert.False(card.TryGetProperty("securitySchemes", out _));

        await AssertError(await client.GetAsync("/a2a/tasks/nao-existe"), HttpStatusCode.NotFound, "TASK_NOT_FOUND");
        await AssertError(await client.PostAsync("/a2a/tasks/nao-existe:cancel", null), HttpStatusCode.NotFound, "TASK_NOT_FOUND");
        await AssertError(await client.PostAsync("/a2a/message:stream", null), HttpStatusCode.BadRequest, "UNSUPPORTED_OPERATION");

        var old = new HttpRequestMessage(HttpMethod.Get, "/a2a/tasks/nao-existe");
        old.Headers.Add("A2A-Version", "0.3");
        await AssertError(await client.SendAsync(old), HttpStatusCode.BadRequest, "VERSION_NOT_SUPPORTED");

        var noRepo = await client.PostAsJsonAsync("/a2a/message:send", new { message = new { parts = new[] { new { text = "Do it" } } } });
        Assert.Equal(HttpStatusCode.BadRequest, noRepo.StatusCode);
        Assert.Contains("metadata.repoPath", await noRepo.Content.ReadAsStringAsync());
    }

    private static async Task AssertError(HttpResponseMessage response, HttpStatusCode status, string reason)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(A2aEndpoints.MediaType, response.Content.Headers.ContentType?.MediaType);
        var error = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error");
        Assert.Equal((int)status, error.GetProperty("code").GetInt32());
        Assert.Equal(reason, error.GetProperty("details")[0].GetProperty("reason").GetString());
    }
}

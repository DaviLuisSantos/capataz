using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>A follow-up message of a chat resumes the session of the previous answer.</summary>
public class ChatSessionTests : IClassFixture<ChatSessionTests.Host>
{
    public sealed class Host : IDisposable
    {
        private readonly CapatazFactory _root = new();
        private readonly WebApplicationFactory<Program> _factory;

        public HttpClient Client { get; }
        public SessionRecordingWorker Worker { get; } = new();

        public Host()
        {
            _root.Settings["Capataz:Workers:fake-session:AnswersInPlace"] = "true";
            _root.Settings["Capataz:Workspaces:MaxContextFileChars"] = "4000";
            _factory = _root.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<IWorker>(Worker)));
            Client = _factory.CreateClient();
        }

        public void Dispose()
        {
            Client.Dispose();
            _factory.Dispose();
            _root.Dispose();
        }
    }

    private readonly HttpClient _client;
    private readonly SessionRecordingWorker _worker;

    public ChatSessionTests(Host host)
    {
        _client = host.Client;
        _worker = host.Worker;
        _worker.Reset();
    }

    private async Task<JobState> SendAsync(string prompt, string? continuesFrom = null, string? workspaceId = null, string? versionOf = null)
    {
        var created = await _client.CreateJobAsync(new
        {
            prompt,
            chat = true,
            continuesFrom,
            workspaceId,
            versionOf,
            allowedWorkers = new[] { "fake-session" },
            effort = "low",
        });
        await _client.ReadJobEventsAsync(created.Id);
        var job = await _client.GetJobAsync(created.Id);
        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        return job;
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_chat_with_no_model_asked_for_runs_the_chat_model_of_the_worker()
    {
        _worker.DefaultChatModel = "chat-model";

        await SendAsync("First message");

        Assert.Equal("chat-model", Assert.Single(_worker.Calls).Settings!.Model);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task The_second_turn_resumes_the_session_of_the_first()
    {
        var first = await SendAsync("First message");
        var second = await SendAsync("Second message", first.Id);

        var calls = _worker.Calls.ToArray();
        Assert.Equal(2, calls.Length);
        // The job state tells the web whether the turn resumed a session.
        Assert.Equal(calls[0].SessionId, first.AnswerSessionId);
        Assert.Null(first.AnswerResumedFrom);
        Assert.Equal(calls[0].SessionId, second.AnswerResumedFrom);
        Assert.True(calls[0].Settings!.KeepSession);
        Assert.Null(calls[0].Settings!.ResumeSession);
        Assert.Equal(calls[0].SessionId, calls[1].Settings!.ResumeSession);
        Assert.Contains("Second message", calls[1].Prompt);
        Assert.DoesNotContain("## Earlier conversation", calls[1].Prompt);
    }


    [Fact]
    [Trait("Category", "Slow")]
    public async Task Resuming_selects_new_sections_once_and_an_edit_beyond_the_prefix_invalidates_the_session()
    {
        async Task<JsonElement> Send(HttpMethod method, string path, object body)
        {
            using var req = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body) };
            req.Headers.Add("X-Test-Local", "1");
            var response = await _client.SendAsync(req);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        var detail = await Send(HttpMethod.Post, "/workspaces", new { name = "Script" });
        var ws = detail.GetProperty("workspace").GetProperty("id").GetString()!;
        var content = "# Abertura\norigem secreta\n" + string.Concat(Enumerable.Range(0, 8).Select(i => $"## Parte {i}\n{new string('x', 1100)}\n"))
            + "## Desfecho\n00:18:42,000 --> 00:18:44,000\nrevelação final";
        var item = await Send(HttpMethod.Post, $"/workspaces/{ws}/context", new { kind = "note", label = "Roteiro", value = content });
        var first = await SendAsync("abertura", workspaceId: ws);
        var second = await SendAsync("desfecho", first.Id);
        var third = await SendAsync("desfecho", second.Id);
        var calls = _worker.Calls.ToArray();
        Assert.Contains("origem secreta", calls[0].Prompt);
        Assert.DoesNotContain("revelação final", calls[0].Prompt);
        Assert.Equal(first.AnswerSessionId, second.AnswerResumedFrom);
        Assert.Contains("00:18:42,000", calls[1].Prompt);
        Assert.DoesNotContain("origem secreta", calls[1].Prompt);
        Assert.DoesNotContain("revelação final", calls[2].Prompt);
        var id = item.GetProperty("id").GetString();
        await Send(HttpMethod.Patch, $"/workspaces/{ws}/context/{id}", new { value = content.Replace("revelação final", "nova resolução") });
        var fourth = await SendAsync("desfecho", third.Id);
        Assert.Null(fourth.AnswerResumedFrom);
        Assert.Contains("nova resolução", _worker.Calls.Last().Prompt);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Another_version_of_an_answer_does_not_read_the_one_it_replaces()
    {
        _worker.StaysInSession = true;
        var first = await SendAsync("First message");
        _worker.Answer = "Discarded answer.";
        var second = await SendAsync("Second message", first.Id);
        Assert.Equal(first.AnswerSessionId, second.AnswerSessionId);

        _worker.Answer = "New answer.";
        var again = await SendAsync("Second message", first.Id);

        // The session of the first turn also holds the second by now: the new version starts from the text up to the first.
        var call = _worker.Calls.Last();
        Assert.Null(call.Settings!.ResumeSession);
        Assert.Contains("First message", call.Prompt);
        Assert.DoesNotContain("Discarded answer.", call.Prompt);
        // Both versions stay, and each goes on from its own session.
        Assert.Equal("Discarded answer.", (await _client.GetJobAsync(second.Id)).Answer);
        Assert.Equal(again.AnswerSessionId, (await SendAsync("Third message", again.Id)).AnswerResumedFrom);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Another_version_of_the_first_request_says_so_and_starts_from_nothing()
    {
        var first = await SendAsync("First message");
        var again = await SendAsync("First message", versionOf: first.Id);

        Assert.Equal(first.Id, again.VersionOf);
        Assert.Null(_worker.Calls.Last().Settings!.ResumeSession);
        Assert.DoesNotContain("## Earlier conversation", _worker.Calls.Last().Prompt);

        using var unknown = await _client.PostAsJsonAsync("/jobs", new { prompt = "x", chat = true, versionOf = "nope" });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_session_that_cannot_be_resumed_is_answered_again_from_scratch()
    {
        var first = await SendAsync("First message");
        _worker.RejectResume = true;
        var second = await SendAsync("Second message", first.Id);

        var calls = _worker.Calls.ToArray();
        Assert.Equal(3, calls.Length);
        Assert.NotNull(calls[1].Settings!.ResumeSession);
        Assert.Null(calls[2].Settings!.ResumeSession);
        Assert.Contains("## Earlier conversation", calls[2].Prompt);
        Assert.Equal("Hello.", second.Answer);
    }
}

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

    private async Task<JobState> SendAsync(string prompt, string? continuesFrom = null)
    {
        var created = await _client.CreateJobAsync(new
        {
            prompt,
            chat = true,
            continuesFrom,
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

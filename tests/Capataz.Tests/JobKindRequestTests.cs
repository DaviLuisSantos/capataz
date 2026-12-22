using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>The kind of a request: validated, and resolved from the request, the thread and the repository.</summary>
public sealed class JobKindRequestTests : IAsyncLifetime
{
    private readonly CapatazFactory _factory = new();
    private WebApplicationFactory<Program>? _host;
    private TempGitRepo _repo = null!;

    public async Task InitializeAsync() => _repo = await TempGitRepo.CreateAsync();

    public Task DisposeAsync()
    {
        _host?.Dispose();
        _factory.Dispose();
        _repo.Dispose();
        return Task.CompletedTask;
    }

    private JobService Start()
    {
        _host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.Configure<CapatazOptions>(o => o.Router.Enabled = false);
            services.AddSingleton<IWorker>(new FakeWorker(new FakeWorkerOptions { Name = "dsh", FileName = "dsh.txt" }));
        }));
        _host.CreateClient();
        return _host.Services.GetRequiredService<JobService>();
    }

    private CreateJobRequest Request(string? kind = null) =>
        new(_repo.Path, "Add the thing", null, null, ["dsh"], null, null, SkipPlan: true, Kind: kind);

    private static async Task WaitTerminalAsync(JobService service, string jobId)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Flow;
        while (!(await service.GetAsync(jobId))!.IsTerminal)
        {
            Assert.True(DateTime.UtcNow < deadline, $"Job {jobId} did not finish.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Unknown_kind_is_rejected()
    {
        var service = Start();

        var ex = await Assert.ThrowsAsync<JobValidationException>(() => service.AcceptAsync(Request("video")));

        Assert.True(ex.Errors.ContainsKey("kind"));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Kind_comes_from_the_request_then_the_thread_then_the_repo_config()
    {
        var service = Start();
        File.WriteAllText(Path.Combine(_repo.Path, RepoConfig.FileName), """{ "kind": "document" }""");

        var configured = await service.CreateAsync(Request());
        var named = await service.CreateAsync(Request("Motion"));
        await WaitTerminalAsync(service, named.Id);
        var continued = await service.CreateAsync(Request() with { ContinuesFrom = named.Id });

        Assert.Equal(JobKinds.Document, configured.Kind);
        Assert.Equal(JobKinds.Motion, named.Kind);
        Assert.Equal(JobKinds.Motion, continued.Kind);
        await WaitTerminalAsync(service, configured.Id);
        await WaitTerminalAsync(service, continued.Id);
    }

    [Fact]
    public async Task A_chat_or_a_question_cannot_carry_a_kind_other_than_code()
    {
        var service = Start();

        foreach (var request in new[] { Request("motion") with { Chat = true }, Request("motion") with { Question = true } })
        {
            var ex = await Assert.ThrowsAsync<JobValidationException>(() => service.AcceptAsync(request));
            Assert.True(ex.Errors.ContainsKey("kind"));
        }
    }
}

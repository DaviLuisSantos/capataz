using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>A worker whose context window cannot hold the prompt is not chosen for the job, unless the request named it.</summary>
public class ContextRoutingCreateTests : IClassFixture<ContextRoutingCreateTests.Host>
{
    public sealed class Host : IDisposable
    {
        public CapatazFactory Factory { get; } = new();
        public HttpClient Client { get; }
        public Host() => Client = Factory.CreateClient();
        public void Dispose() => Factory.Dispose();
    }

    private const string PassingBuild = "git cat-file -e HEAD:README.md";

    // About 57 thousand tokens, so a job needs a window of about 96 thousand; a short prompt needs about 26 thousand.
    private static readonly string BigPrompt = "Build the thing. " + new string('x', 200_000);

    private readonly CapatazFactory _factory;
    private readonly HttpClient _client;

    public ContextRoutingCreateTests(Host host)
    {
        _factory = host.Factory;
        _client = host.Client;
        _factory.Lead.Reset();
        _factory.ResetWorkers();
    }

    private JobService Service => _factory.Services.GetRequiredService<JobService>();

    private CapatazOptions Settings => _factory.Services.GetRequiredService<IOptions<CapatazOptions>>().Value;

    private Task<JobState> CreateAsync(string repo, string prompt, IReadOnlyList<string>? workers = null, bool? skipPlan = null) =>
        Service.CreateAsync(new CreateJobRequest(repo, prompt, PassingBuild, PassingBuild, workers, null, null, SkipPlan: skipPlan));

    private async Task FinishAsync(JobState created)
    {
        await Service.CancelAsync(created.Id);
        await _client.WaitForJobTerminalAsync(created.Id);
    }

    /// <summary>Gives fake-a a window of 50 thousand tokens for the duration of a test.</summary>
    private IDisposable SmallWindow(bool routing = true)
    {
        Settings.Workers["fake-a"] = new WorkerEntryOptions { MaxContextTokens = 50_000 };
        Settings.ContextRouting.Enabled = routing;
        return new Restore(Settings);
    }

    private sealed class Restore(CapatazOptions settings) : IDisposable
    {
        public void Dispose()
        {
            settings.Workers.Remove("fake-a");
            settings.ContextRouting.Enabled = true;
        }
    }

    [Fact]
    public async Task Records_the_estimated_size_of_the_prompt()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var small = await CreateAsync(repo.Path, "Build the thing", ["fake-a"], skipPlan: true);
        var big = await CreateAsync(repo.Path, BigPrompt, ["fake-a"], skipPlan: true);

        Assert.True(small.PromptTokens > 0);
        Assert.True(big.PromptTokens > small.PromptTokens + 50_000);
        await FinishAsync(small);
        await FinishAsync(big);
    }

    [Fact]
    public async Task Default_workers_that_cannot_hold_a_big_prompt_are_left_out()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var _ = SmallWindow();

        var created = await CreateAsync(repo.Path, BigPrompt);

        Assert.DoesNotContain("fake-a", created.AllowedWorkers);
        Assert.Contains("fake-b", created.AllowedWorkers);
        await FinishAsync(created);
    }

    [Fact]
    public async Task Default_workers_stay_when_the_prompt_fits_their_window()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var _ = SmallWindow();

        var created = await CreateAsync(repo.Path, "Build the thing");

        Assert.Contains("fake-a", created.AllowedWorkers);
        Assert.Contains("fake-b", created.AllowedWorkers);
        await FinishAsync(created);
    }

    [Fact]
    public async Task Default_workers_stay_when_context_routing_is_off()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var _ = SmallWindow(routing: false);

        var created = await CreateAsync(repo.Path, BigPrompt);

        Assert.Contains("fake-a", created.AllowedWorkers);
        await FinishAsync(created);
    }

    [Fact]
    public async Task Workers_named_by_the_request_are_never_left_out()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var _ = SmallWindow();

        var created = await CreateAsync(repo.Path, BigPrompt, ["fake-a", "fake-b"], skipPlan: true);

        Assert.Equal(["fake-a", "fake-b"], created.AllowedWorkers);
        await FinishAsync(created);
    }

    [Fact]
    public async Task Race_pool_leaves_out_the_worker_whose_window_is_too_small()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var _ = SmallWindow();

        var created = await Service.CreateAsync(new CreateJobRequest(
            repo.Path, BigPrompt, PassingBuild, PassingBuild, ["fake-a", "fake-b", "fake-c"], null, null, Race: 2));

        Assert.Equal(["fake-b", "fake-c"], created.AllowedWorkers);
        await FinishAsync(created);
    }
}

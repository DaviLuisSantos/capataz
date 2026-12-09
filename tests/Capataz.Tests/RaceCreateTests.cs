using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>What <c>JobService.CreateAsync</c> decides for a race: the contestants and the job's shape.</summary>
public class RaceCreateTests : IClassFixture<RaceCreateTests.Host>
{
    public sealed class Host : IDisposable
    {
        public CapatazFactory Factory { get; } = new();
        public HttpClient Client { get; }
        public Host() => Client = Factory.CreateClient();
        public void Dispose() => Factory.Dispose();
    }

    private const string PassingBuild = "git cat-file -e HEAD:README.md";

    private readonly CapatazFactory _factory;
    private readonly HttpClient _client;

    public RaceCreateTests(Host host)
    {
        _factory = host.Factory;
        _client = host.Client;
        _factory.Lead.Reset();
        _factory.ResetWorkers();
    }

    private JobService Service => _factory.Services.GetRequiredService<JobService>();

    private CapatazOptions Settings => _factory.Services.GetRequiredService<IOptions<CapatazOptions>>().Value;

    private Task<JobState> CreateAsync(
        string repo, IReadOnlyList<string>? workers, int? race, bool? planOnly = null, bool? question = null,
        bool? skipPlan = null, string? model = null, string prompt = "Build the thing") =>
        Service.CreateAsync(new CreateJobRequest(
            repo, prompt, PassingBuild, PassingBuild, workers, null, planOnly, SkipPlan: skipPlan, Question: question,
            Model: model, Race: race));

    /// <summary>Stops the job and waits for its end, so that no worker is still running when the repository goes away.</summary>
    private async Task FinishAsync(JobState created)
    {
        await Service.CancelAsync(created.Id);
        await _client.WaitForJobTerminalAsync(created.Id);
    }

    [Fact]
    public async Task Race_gives_the_whole_request_to_one_worker_per_family_without_a_plan_or_a_decision()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var created = await CreateAsync(repo.Path, ["fake-c", "fake-a", "fake-b"], race: 2);

        Assert.Equal(2, created.RaceSize);
        // Same cost rank and a different family each: the first two by name.
        Assert.Equal(["fake-a", "fake-b"], created.AllowedWorkers);
        Assert.True(created.SkipPlan);
        Assert.False(created.EscalateOnFailure);
        Assert.False(created.Question);
        Assert.Null(created.Decision);
        Assert.True(created.PromptTokens > 0);
        await FinishAsync(created);
    }

    [Fact]
    public async Task Race_takes_the_claude_worker_into_the_cast()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var created = await CreateAsync(repo.Path, ["claude", "fake-a"], race: 2);

        // The cheapest first: claude is the most expensive of the catalog.
        Assert.Equal(["fake-a", "claude"], created.AllowedWorkers);
        await FinishAsync(created);
    }

    [Fact]
    public async Task Race_without_enough_families_names_the_eligible_workers()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Settings.Workers["fake-a"] = new WorkerEntryOptions { ModelFamily = "shared" };
        Settings.Workers["fake-b"] = new WorkerEntryOptions { ModelFamily = "shared" };
        try
        {
            var ex = await Assert.ThrowsAsync<JobValidationException>(() => CreateAsync(repo.Path, ["fake-a", "fake-b"], race: 2));

            var message = Assert.Single(ex.Errors["race"]);
            Assert.Contains("--race 2 precisa de 2 workers de famílias diferentes", message);
            Assert.Contains("fake-a", message);
            Assert.Contains("fake-b", message);
        }
        finally
        {
            Settings.Workers.Remove("fake-a");
            Settings.Workers.Remove("fake-b");
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Race_outside_the_allowed_range_is_refused(int race)
    {
        using var repo = await TempGitRepo.CreateAsync();

        var ex = await Assert.ThrowsAsync<JobValidationException>(
            () => CreateAsync(repo.Path, ["fake-a", "fake-b", "fake-c"], race));

        Assert.Contains("between 2 and 3", Assert.Single(ex.Errors["race"]));
    }

    [Fact]
    public async Task Race_cannot_be_plan_only()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var ex = await Assert.ThrowsAsync<JobValidationException>(
            () => CreateAsync(repo.Path, ["fake-a", "fake-b"], race: 2, planOnly: true));

        Assert.True(ex.Errors.ContainsKey("race"));
    }

    [Fact]
    public async Task Race_cannot_be_a_question()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var ex = await Assert.ThrowsAsync<JobValidationException>(
            () => CreateAsync(repo.Path, ["fake-a", "fake-b"], race: 2, question: true));

        Assert.True(ex.Errors.ContainsKey("race"));
    }

    [Fact]
    public async Task Race_cannot_ask_for_a_plan()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var ex = await Assert.ThrowsAsync<JobValidationException>(
            () => CreateAsync(repo.Path, ["fake-a", "fake-b"], race: 2, skipPlan: false));

        Assert.True(ex.Errors.ContainsKey("race"));
    }

    [Fact]
    public async Task Race_cannot_name_a_model()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var ex = await Assert.ThrowsAsync<JobValidationException>(
            () => CreateAsync(repo.Path, ["fake-a", "fake-b"], race: 2, model: "sonnet"));

        Assert.True(ex.Errors.ContainsKey("race"));
    }

    [Fact]
    public async Task Job_without_race_records_no_race()
    {
        using var repo = await TempGitRepo.CreateAsync();

        var created = await CreateAsync(repo.Path, ["fake-a"], race: null, skipPlan: true);

        Assert.Null(created.RaceSize);
        Assert.Equal(["fake-a"], created.AllowedWorkers);
        await FinishAsync(created);
    }
}

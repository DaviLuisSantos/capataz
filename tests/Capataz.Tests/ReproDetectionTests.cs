using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>When a job is marked to check that its tests fail on the base commit (a bug fix, or when the request says so).</summary>
public class ReproDetectionTests : IClassFixture<ReproDetectionTests.Host>
{
    public sealed class Host : IDisposable
    {
        public CapatazFactory Factory { get; } = new();
        public HttpClient Client { get; }
        public Host() => Client = Factory.CreateClient();
        public void Dispose() => Factory.Dispose();
    }

    private const string PassingBuild = "git cat-file -e HEAD:README.md";
    private const string BugPrompt = "Fix the crash when the email is empty";

    private readonly CapatazFactory _factory;
    private readonly HttpClient _client;

    public ReproDetectionTests(Host host)
    {
        _factory = host.Factory;
        _client = host.Client;
        _factory.Lead.Reset();
        _factory.ResetWorkers();
        Repro.Mode = "off"; // the factory's default
    }

    private JobService Service => _factory.Services.GetRequiredService<JobService>();

    private ReproOptions Repro => _factory.Services.GetRequiredService<IOptions<CapatazOptions>>().Value.Repro;

    private async Task<JobState> CreateAsync(
        string repo, string prompt, bool? reproTest = null, bool? question = null, bool? planOnly = null,
        string? testCommand = PassingBuild)
    {
        var created = await Service.CreateAsync(new CreateJobRequest(
            repo, prompt, testCommand, PassingBuild, ["fake-a"], null, planOnly, SkipPlan: true, Question: question,
            ReproTest: reproTest));
        await Service.CancelAsync(created.Id);
        await _client.WaitForJobTerminalAsync(created.Id);
        return created;
    }

    [Fact]
    public async Task Auto_mode_marks_a_bug_fix()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Repro.Mode = "auto";

        var created = await CreateAsync(repo.Path, BugPrompt);

        Assert.True(created.ReproTest);
    }

    [Fact]
    public async Task Auto_mode_leaves_a_feature_alone()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Repro.Mode = "auto";

        var created = await CreateAsync(repo.Path, "Add an export button to the report page");

        Assert.False(created.ReproTest);
    }

    [Fact]
    public async Task Off_mode_marks_nothing_by_itself()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Repro.Mode = "off";

        var created = await CreateAsync(repo.Path, BugPrompt);

        Assert.False(created.ReproTest);
    }

    [Fact]
    public async Task The_request_can_turn_the_check_on_even_when_the_mode_is_off()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Repro.Mode = "off";

        var created = await CreateAsync(repo.Path, "Add an export button to the report page", reproTest: true);

        Assert.True(created.ReproTest);
    }

    [Fact]
    public async Task The_request_can_turn_the_check_off_for_a_bug_fix()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Repro.Mode = "auto";

        var created = await CreateAsync(repo.Path, BugPrompt, reproTest: false);

        Assert.False(created.ReproTest);
    }

    [Fact]
    public async Task A_job_without_a_test_command_is_never_marked()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Repro.Mode = "auto";

        var created = await CreateAsync(repo.Path, BugPrompt, reproTest: true, testCommand: null);

        Assert.False(created.ReproTest);
    }

    [Fact]
    public async Task A_question_is_never_marked()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Repro.Mode = "auto";

        var created = await CreateAsync(repo.Path, BugPrompt, reproTest: true, question: true);

        Assert.False(created.ReproTest);
    }

    [Fact]
    public async Task A_plan_only_job_is_never_marked()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Repro.Mode = "auto";

        var created = await CreateAsync(repo.Path, BugPrompt, reproTest: true, planOnly: true);

        Assert.False(created.ReproTest);
    }
}

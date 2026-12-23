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

    /// <summary>Takes every request for a question, as the real one did with "Escreva um comunicado...".</summary>
    private sealed class QuestionRouter : IRouter
    {
        public Task<RouteDecision> DecideAsync(RouteRequest request, CancellationToken ct) =>
            Task.FromResult(new RouteDecision(true, "dsh", null, null, false, "reason", "haiku"));
    }

    private JobService Start(bool routed = false, bool cheapPlans = true)
    {
        _host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.Configure<CapatazOptions>(o => (o.Router.Enabled, o.Router.PlanForCheapWorkers) = (routed, cheapPlans));
            if (routed)
                services.AddSingleton<IRouter>(new QuestionRouter());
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

    [Theory]
    [InlineData("document", ChangeOrderTests.Announcement, null, false)]
    [InlineData("document", "Explique a estrutura do documento, sem alterar nenhum arquivo", null, true)]
    [InlineData("document", "Que fontes o tema usa? Não altere nada.", null, true)]
    [InlineData("document", "Me diga quais fontes o tema usa. Não altere nada no repositório.", null, true)]
    [InlineData("motion", "Um vídeo curto sobre a feira", null, false)]
    [InlineData("general", "Pode escrever um relatório da feira?", null, false)]
    [InlineData("document", "O comunicado tem sumário?", null, true)]
    [InlineData("document", "Escreva um comunicado sobre a feira", true, true)]
    [InlineData("code", "Escreva um comunicado sobre a feira", null, true)]
    public async Task In_a_folder_of_a_kind_the_router_cannot_turn_an_order_into_a_question(
        string kind, string prompt, bool? asked, bool question)
    {
        var service = Start(routed: true);
        File.WriteAllText(Path.Combine(_repo.Path, RepoConfig.FileName), $$"""{ "kind": "{{kind}}" }""");

        var job = await service.CreateAsync(new CreateJobRequest(_repo.Path, prompt, null, null, null, null, null, Question: asked));

        Assert.Equal((question, question ? JobKinds.Code : kind), (job.Question, job.Kind));
        await WaitTerminalAsync(service, job.Id);
    }

    [Theory]
    [InlineData("motion", "Um vídeo narrado sobre a feira", null, true)]
    [InlineData("motion", "Um vídeo sobre a feira, sem narração", null, false)]
    [InlineData("motion", "Um vídeo narrado sobre a feira", true, false)]
    [InlineData("code", "Add a narrated tour", null, false)]
    public async Task A_narrated_video_is_planned_unless_the_request_says_otherwise(string kind, string prompt, bool? skipPlan, bool planned)
    {
        var service = Start(routed: true, cheapPlans: false);

        var job = await service.CreateAsync(
            new CreateJobRequest(_repo.Path, prompt, null, null, null, null, null, SkipPlan: skipPlan, Kind: kind, Question: false));

        Assert.Equal(planned, !job.SkipPlan);
        await service.CancelAsync(job.Id);
        await WaitTerminalAsync(service, job.Id);
    }

    [Theory]
    [InlineData("Inclua uma tabela de horários", false)]
    [InlineData("E quantas páginas tem?", true)]
    public async Task In_a_thread_of_a_kind_the_router_cannot_turn_an_order_into_a_question(string prompt, bool question)
    {
        var service = Start(routed: true);
        var first = await service.CreateAsync(Request("document"));
        await WaitTerminalAsync(service, first.Id);

        var job = await service.CreateAsync(new CreateJobRequest(_repo.Path, prompt, null, null, null, null, null, ContinuesFrom: first.Id));

        Assert.Equal((question, question ? JobKinds.Code : JobKinds.Document), (job.Question, job.Kind));
        await WaitTerminalAsync(service, job.Id);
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

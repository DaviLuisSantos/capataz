using Capataz.Tests.Support;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Core.Workers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text;
using System.Text.Json;

namespace Capataz.Tests;

/// <summary>
/// Not a real test: seeds demo jobs for the visual check of the Web UI, at no cost (no worker, no Claude).
/// It only runs when CAPATAZ_UI_SEED (a Capataz data directory) and CAPATAZ_UI_REPO (an existing git repository)
/// are set; otherwise it returns at once and passes. The ids are written to CAPATAZ_UI_SEED/seeded.txt
/// (read by <see cref="UiCapture"/>).
/// Seed before starting the server, or while it runs: a server restart marks a job without a terminal event
/// (the "running" one) as interrupted.
/// </summary>
public class UiDemoSeeder
{
    private const string BuildCommand = "dotnet build";
    private const string TestCommand = "dotnet test";
    private const string SyntheticAcceptance = "The request is done and the build and tests pass.";

    [Fact]
    public async Task SeedDemoJobs()
    {
        var seedDir = Environment.GetEnvironmentVariable("CAPATAZ_UI_SEED");
        var repoDir = Environment.GetEnvironmentVariable("CAPATAZ_UI_REPO");
        if (string.IsNullOrWhiteSpace(seedDir) || string.IsNullOrWhiteSpace(repoDir))
            return;

        var git = new GitClient();
        var repo = Path.GetFullPath((await git.RunCheckedAsync(repoDir, ["rev-parse", "--show-toplevel"])).Trim());
        var baseCommit = (await git.RunCheckedAsync(repo, ["rev-parse", "HEAD"])).Trim();

        var paths = new DataPaths(seedDir);
        var services = new ServiceCollection();
        services.AddDbContextFactory<CapatazDbContext>(o => o.UseSqlite($"Data Source={paths.DatabasePath}"));
        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IDbContextFactory<CapatazDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
        {
            await db.Database.MigrateAsync();
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
        }

        var clock = new SeedClock();
        var store = new SqliteEventStore(factory, new TaskEventHub(), clock);
        var recorder = Build.ToolCallRecorder(paths, clock, NullLogger<ToolCallRecorder>.Instance);
        var seeder = new Seeder(store, clock, git, repo, baseCommit, paths.Root, paths, recorder);

        var now = DateTimeOffset.UtcNow;
        var approved = await seeder.ApprovedWithPlanAsync(now.AddHours(-3));
        var failed = await seeder.FailedAsync(now.AddHours(-2));
        var noPlan = await seeder.ApprovedWithoutPlanAsync(now.AddHours(-1));
        var running = await seeder.RunningAsync(now.AddMinutes(-4));
        var unverified = await seeder.UnverifiedAsync(now.AddMinutes(-40));
        var (escalatedFrom, escalatedTo) = await seeder.EscalatedAsync(now.AddMinutes(-30));
        var old = await seeder.OldRawOnlyAsync(now.AddHours(-5));
        var big = await seeder.BigAsync(now.AddMinutes(-100));

        await File.WriteAllLinesAsync(Path.Combine(paths.Root, "seeded.txt"),
        [
            $"repo={repo}",
            $"approved={approved}",
            $"failed={failed}",
            $"approved-no-plan={noPlan}",
            $"running={running}",
            $"unverified={unverified}",
            $"escalated={escalatedFrom}",
            $"escalated-to={escalatedTo}",
            // The five cases of the activity timeline. The first three are the jobs above, with their tool calls recorded.
            $"activity-running={running}",
            $"activity-done={approved}",
            $"activity-failed={failed}",
            $"activity-old={old}",
            $"activity-big={big}",
        ]);

        SqliteConnection.ClearAllPools();
    }

    private sealed class SeedClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;

        public void Set(DateTimeOffset at) => _now = at;
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    /// <summary>
    /// One run of a worker: every line goes to the raw log of its task (the Console) and through a <see cref="ToolCallRun"/>
    /// (the activity file), the same two paths the real publishers take. The lines are in the real Claude stream format
    /// (tool_use / tool_result) and in the synthetic one of ACP and Gemini (tool_call / tool_call_update).
    /// </summary>
    private sealed class CallScript : IDisposable
    {
        private readonly SeedClock _clock;
        private readonly ToolCallRun? _run;
        private readonly StreamWriter _raw;
        private readonly bool _leaveOpen;
        private int _n;

        public CallScript(DataPaths paths, SeedClock clock, ToolCallRecorder? recorder, string jobId, string taskId,
            string? subtaskId, ToolCallSource source, string worker, bool leaveOpen = false)
        {
            _clock = clock;
            _leaveOpen = leaveOpen;
            _run = recorder?.Begin(jobId, taskId, subtaskId, source, worker);
            _raw = new StreamWriter(paths.WorkerLog(taskId), append: true, new UTF8Encoding(false));
        }

        private void Line(object line, int afterMs)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(afterMs));
            var json = JsonSerializer.Serialize(line);
            _raw.WriteLine(json);
            _raw.Flush();
            _run?.Feed(json);
        }

        /// <summary>A Claude tool_use; returns the id to close with <see cref="End"/>.</summary>
        public string Start(string name, object input, int afterMs = 200)
        {
            var id = $"toolu_{++_n:D5}";
            Line(new { type = "assistant", message = new { content = new object[] { new { type = "tool_use", id, name, input } } } }, afterMs);
            return id;
        }

        public void End(string id, int afterMs = 400, bool error = false, string text = "ok") =>
            Line(new { type = "user", message = new { content = new object[] { new { type = "tool_result", tool_use_id = id, content = text, is_error = error } } } }, afterMs);

        public void Call(string name, object input, int ms = 400, string? error = null) =>
            End(Start(name, input), ms, error is not null, error ?? "ok");

        public void Read(string file, int ms = 300) => Call("Read", new { file_path = file }, ms);
        public void Grep(string pattern, string path, int ms = 500) => Call("Grep", new { pattern, path }, ms);
        public void Edit(string file, int ms = 600) =>
            Call("Edit", new { file_path = file, old_string = "a", new_string = "b" }, ms);
        public void Bash(string command, int ms = 3000, string? error = null) =>
            Call("Bash", new { command, description = "Run " + command.Split(' ')[0] }, ms, error);

        /// <summary>A call in the synthetic ACP/Gemini format.</summary>
        public void Synthetic(string callId, string tool, string kind, object input, int ms = 400, string? error = null)
        {
            Line(new { type = "tool_call", callId, tool, kind, input }, 200);
            object end = error is null
                ? new { type = "tool_call_update", callId, status = "completed" }
                : new { type = "tool_call_update", callId, status = "failed", exitCode = 1, error };
            Line(end, ms);
        }

        public void Dispose()
        {
            _raw.Dispose();
            if (!_leaveOpen) _run?.Dispose();
        }
    }

    private sealed class Seeder(IEventStore store, SeedClock clock, GitClient git, string repo, string baseCommit, string dataRoot,
        DataPaths paths, ToolCallRecorder recorder)
    {
        private static readonly string[] GitIdentity =
            ["-c", "user.name=Capataz Demo", "-c", "user.email=demo@localhost", "-c", "commit.gpgsign=false"];

        // (a) Approved, plan with 2 subtasks, real integration branch with 3 changed files.
        public async Task<string> ApprovedWithPlanAsync(DateTimeOffset start)
        {
            var jobId = NewJobId(start);
            var prompt = "Adicionar uma saudação configurável (classe Greeter) e testes para ela";
            var s1Branch = JobScheduler.BranchName(jobId, "s1");
            var s2Branch = JobScheduler.BranchName(jobId, "s2");
            var integration = JobIntegrator.BranchName(jobId);

            var s1Commit = await CommitOnBranchAsync(s1Branch, baseCommit, "s1: Criar a classe Greeter", dir =>
            {
                RewriteReadme(dir, "Saudação configurável (demonstração)");
                WriteFile(dir, "src/Greeter.cs",
                    "namespace Demo;\n\npublic sealed class Greeter(string greeting = \"Olá\")\n{\n    public string Greet(string name) => $\"{greeting}, {name}!\";\n}\n");
            });
            var s2Commit = await CommitOnBranchAsync(s2Branch, s1Branch, "s2: Testes do Greeter", dir =>
                WriteFile(dir, "tests/GreeterTests.cs",
                    "namespace Demo.Tests;\n\npublic class GreeterTests\n{\n    [Fact]\n    public void Greets_By_Name() => Assert.Equal(\"Olá, Davi!\", new Greeter().Greet(\"Davi\"));\n}\n"));
            var integrationCommit = await MergeOnBranchAsync(integration, [s1Branch, s2Branch], $"Integração do job {jobId[^8..]}");

            var plan = new Plan(
            [
                new Subtask("s1", "Criar a classe Greeter", "Criar src/Greeter.cs com a saudação configurável e citar no README.",
                    ["src/Greeter.cs", "README.md"], [], "A classe compila.", "dsh"),
                new Subtask("s2", "Escrever os testes do Greeter", "Cobrir a saudação padrão e a personalizada.",
                    ["tests/GreeterTests.cs"], ["s1"], "Os testes passam.", "dsh"),
            ], "Duas etapas: a classe e depois os testes.");

            clock.Set(start);
            await Job(jobId, JobEventTypes.JobCreated, NewJob(prompt, skipPlan: false), 0);
            await Job(jobId, JobEventTypes.PlanRequested, new PlanRequested(1, "claude", true, null), 1);
            await Job(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, plan, [],
                [new LeadUsage(new TokenUsage(2400, 0, 0, 610, 0), 0.0412m, 8400, "claude-sonnet", true)]), 9);

            await RunSubtaskAsync(jobId, "s1", "dsh", s1Branch, [], s1Commit, ["README.md", "src/Greeter.cs"], 41, 0.0187m, 18_200, passed: true, null,
                during: taskId =>
                {
                    using var c = Script(jobId, taskId, "s1", ToolCallSource.Worker, "dsh");
                    c.Read("README.md");
                    c.Grep("class Greeter", "src");
                    c.Read("src/Program.cs");
                    c.Read("src/Config.cs");
                    c.Read("src/Greeter.cs", 200);
                    c.Call("Read", new { file_path = "src/Greeting.cs" }, 150, "File does not exist.");
                    c.Call("Write", new { file_path = "src/Greeter.cs", content = "namespace Demo;" }, 700);
                    c.Edit("README.md");
                    c.Bash("dotnet build", 4200);
                });
            await RunSubtaskAsync(jobId, "s2", "dsh", s2Branch, [s1Branch], s2Commit, ["tests/GreeterTests.cs"], 30, 0.0124m, 11_400, passed: true, null,
                during: taskId =>
                {
                    using var c = Script(jobId, taskId, "s2", ToolCallSource.Worker, "dsh");
                    c.Synthetic("a1", "read_file", "read", new { file_path = "src/Greeter.cs" });
                    c.Synthetic("a2", "read_file", "read", new { file_path = "tests/Demo.Tests.csproj" });
                    c.Synthetic("a3", "write_file", "edit", new { file_path = "tests/GreeterTests.cs" }, 700);
                    c.Synthetic("a4", "run_shell_command", "execute", new { command = "dotnet test --filter Greeter" }, 5200);
                });

            await Job(jobId, JobEventTypes.IntegrationStarted, new IntegrationStarted(integration, [s1Branch, s2Branch]), 2);
            await Job(jobId, JobEventTypes.IntegrationMerged, new IntegrationMerged(integration, integrationCommit), 3);
            await Job(jobId, JobEventTypes.JobVerifyStarted, new JobVerifyStarted(TestCommand, integrationCommit), 1);
            await Job(jobId, JobEventTypes.JobVerifyFinished, new JobVerifyFinished(true, 0, false, PassingOutput), 24);
            await Job(jobId, JobEventTypes.JobCompleted,
                new JobCompleted(false, ["s1", "s2"], [s1Branch, s2Branch], integration, integrationCommit), 1);
            return jobId;
        }

        // (b) Failed with needs_human and ~10 lines of test output.
        public async Task<string> FailedAsync(DateTimeOffset start)
        {
            var jobId = NewJobId(start);
            var prompt = "Corrigir o cálculo de desconto no carrinho e cobrir o caso de cupom expirado";
            var s1Branch = JobScheduler.BranchName(jobId, "s1");
            var s2Branch = JobScheduler.BranchName(jobId, "s2");

            var plan = new Plan(
            [
                new Subtask("s1", "Corrigir o cálculo do desconto", "Arredondar o desconto por item.",
                    ["src/Cart.cs"], [], "O desconto bate com o esperado.", "dsh"),
                new Subtask("s2", "Tratar cupom expirado", "Recusar cupom vencido com mensagem clara.",
                    ["src/Coupons.cs"], ["s1"], "Cupom vencido é recusado.", "dsh"),
            ]);

            clock.Set(start);
            await Job(jobId, JobEventTypes.JobCreated, NewJob(prompt, skipPlan: false), 0);
            await Job(jobId, JobEventTypes.PlanRequested, new PlanRequested(1, "claude", true, null), 1);
            await Job(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, plan, [],
                [new LeadUsage(new TokenUsage(2100, 0, 0, 480, 0), 0.0356m, 7300, "claude-sonnet", true)]), 8);

            await RunSubtaskAsync(jobId, "s1", "dsh", s1Branch, [], baseCommit, ["src/Cart.cs"], 52, 0.0210m, 21_000, passed: true, null,
                during: taskId =>
                {
                    using var c = Script(jobId, taskId, "s1", ToolCallSource.Worker, "dsh");
                    c.Grep("Discount", "src");
                    c.Read("src/Cart.cs");
                    c.Read("tests/CartTests.cs");
                    c.Edit("src/Cart.cs");
                    c.Bash("dotnet test --filter Cart", 4800);
                });
            await RunSubtaskAsync(jobId, "s2", "dsh", s2Branch, [s1Branch], baseCommit, ["src/Coupons.cs"], 47, 0.0198m, 19_500, passed: false,
                ["Coupons.cs(18,31): error CS0103: The name 'Expired' does not exist in the current context", "Build FAILED."],
                during: taskId =>
                {
                    using var c = Script(jobId, taskId, "s2", ToolCallSource.Worker, "dsh");
                    c.Read("src/Coupons.cs");
                    c.Read("src/Cart.cs");
                    c.Grep("Expired", "src");
                    c.Edit("src/Coupons.cs");
                    c.Bash("dotnet build", 3900,
                        "Exit code 1\nCoupons.cs(18,31): error CS0103: The name 'Expired' does not exist in the current context");
                });

            const string target = "subtask:s2";
            await Job(jobId, JobEventTypes.RepairStarted, new RepairStarted(target, 1, 1, "dsh", "build_failed"), 2, "s2");
            using (var c = Script(jobId, NewId(clock.GetUtcNow()), "s2", ToolCallSource.Repair, "dsh"))
            {
                c.Read("src/Coupons.cs");
                c.Edit("src/Coupons.cs");
                c.Bash("dotnet build", 3600, "Exit code 1\nCoupons.cs(18,31): error CS0103: The name 'Expired' does not exist");
            }
            await Job(jobId, JobEventTypes.RepairFinished,
                new RepairFinished(target, 1, 1, false, "dsh", new TokenUsage(3100, 0, 0, 420, 0), 0.0210m, 24_000, "build still fails"), 24, "s2");
            await Job(jobId, JobEventTypes.EscalationStarted, new EscalationStarted(target, 1, 2, "claude"), 1, "s2");
            using (var c = Script(jobId, NewId(clock.GetUtcNow()), "s2", ToolCallSource.Repair, "claude"))
            {
                c.Grep("class Coupon", "src");
                c.Read("src/Coupons.cs");
                c.Edit("src/Coupons.cs");
                c.Bash("dotnet build", 3800, "Exit code 1\nCoupons.cs(18,31): error CS0103: The name 'Expired' does not exist");
            }
            await Job(jobId, JobEventTypes.RepairFinished,
                new RepairFinished(target, 2, 1, false, "claude", new TokenUsage(5200, 0, 0, 900, 0), 0.1830m, 38_000, "build still fails"), 38, "s2");
            await Job(jobId, JobEventTypes.JobFailed,
                new JobFailed(JobRunner.NeedsHuman, ["s1"], JobRunner.NeedsHuman, FailingOutput), 1);
            return jobId;
        }

        // (c) Approved without a plan (skipPlan): a single "main" subtask.
        public async Task<string> ApprovedWithoutPlanAsync(DateTimeOffset start)
        {
            var jobId = NewJobId(start);
            var prompt = "Renomear o método Calc para Calculate em todo o projeto";
            var branch = JobScheduler.BranchName(jobId, "main");
            var integration = JobIntegrator.BranchName(jobId);

            var commit = await CommitOnBranchAsync(branch, baseCommit, "main: " + prompt, dir =>
            {
                RewriteReadme(dir, "Calculadora (demonstração)");
                WriteFile(dir, "src/Calculator.cs",
                    "namespace Demo;\n\npublic static class Calculator\n{\n    public static int Calculate(int a, int b) => a + b;\n}\n");
                WriteFile(dir, "docs/RENAMES.md", "# Renomeações\n\n- `Calc` agora é `Calculate`.\n");
            });
            var integrationCommit = await MergeOnBranchAsync(integration, [branch], $"Integração do job {jobId[^8..]}");

            var plan = new Plan(
            [
                new Subtask("main", prompt, prompt, [], [], SyntheticAcceptance, "dsh"),
            ]);

            clock.Set(start);
            await Job(jobId, JobEventTypes.JobCreated, NewJob(prompt, skipPlan: true), 0);
            await Job(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, plan, [], []), 0);

            await RunSubtaskAsync(jobId, "main", "dsh", branch, [], commit, ["README.md", "src/Calculator.cs", "docs/RENAMES.md"], 63, 0.0301m, 27_800, passed: true, null);

            await Job(jobId, JobEventTypes.IntegrationStarted, new IntegrationStarted(integration, [branch]), 1);
            await Job(jobId, JobEventTypes.IntegrationMerged, new IntegrationMerged(integration, integrationCommit), 2);
            await Job(jobId, JobEventTypes.JobVerifyStarted, new JobVerifyStarted(TestCommand, integrationCommit), 1);
            await Job(jobId, JobEventTypes.JobVerifyFinished, new JobVerifyFinished(true, 0, false, PassingOutput), 19);
            await Job(jobId, JobEventTypes.JobCompleted,
                new JobCompleted(false, ["main"], [branch], integration, integrationCommit), 1);
            return jobId;
        }

        // (d) Running: no terminal event.
        public async Task<string> RunningAsync(DateTimeOffset start)
        {
            var jobId = NewJobId(start);
            var prompt = "Adicionar paginação à listagem de clientes";
            var s1Branch = JobScheduler.BranchName(jobId, "s1");

            var plan = new Plan(
            [
                new Subtask("s1", "Paginar a consulta de clientes", "Receber página e tamanho e devolver o total.",
                    ["src/Customers.cs"], [], "A consulta devolve só a página pedida.", "dsh"),
                new Subtask("s2", "Mostrar a paginação na tela", "Botões de página anterior e próxima.",
                    ["src/CustomersView.cs"], ["s1"], "A tela navega entre páginas.", "dsh"),
            ]);

            clock.Set(start);
            await Job(jobId, JobEventTypes.JobCreated, NewJob(prompt, skipPlan: false), 0);
            await Job(jobId, JobEventTypes.PlanRequested, new PlanRequested(1, "claude", true, null), 1);
            await Job(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, plan, [],
                [new LeadUsage(new TokenUsage(2250, 0, 0, 530, 0), 0.0384m, 7900, "claude-sonnet", true)]), 8);

            await RunSubtaskAsync(jobId, "s1", "dsh", s1Branch, [], baseCommit, ["src/Customers.cs"], 33, 0.0150m, 14_000, passed: true, null,
                during: t =>
                {
                    using var c = Script(jobId, t, "s1", ToolCallSource.Worker, "dsh");
                    c.Read("src/Customers.cs");
                    c.Grep("GetCustomers", "src");
                    c.Edit("src/Customers.cs");
                    c.Bash("dotnet build", 3500);
                });

            // The second subtask is mid-run: its last call has no result. The run is left open, as the process of a real run would be;
            // a server that did not start it reads that call as "unknown".
            var taskId = NewId(clock.GetUtcNow());
            var s2Branch = JobScheduler.BranchName(jobId, "s2");
            await Job(jobId, JobEventTypes.SubtaskScheduled, new SubtaskScheduled("s2", taskId, "dsh", s2Branch, [s1Branch]), 1);
            await Task_(taskId, jobId, "s2", EventTypes.TaskCreated, TaskCreatedPayload("s2", "dsh", s2Branch, [s1Branch]), 0);
            await Task_(taskId, jobId, "s2", EventTypes.WorkerStarted, new WorkerStarted("dsh"), 1);
            using (var c = Script(jobId, taskId, "s2", ToolCallSource.Worker, "dsh", leaveOpen: true))
            {
                c.Read("src/CustomersView.cs");
                c.Read("src/Customers.cs");
                c.Edit("src/CustomersView.cs");
                c.Start("Bash", new { command = "dotnet test --filter Customers" });
            }
            return jobId;
        }

        // (e) Completed without verification: the job has no test command, so it skips the final verify.
        public async Task<string> UnverifiedAsync(DateTimeOffset start)
        {
            var jobId = NewJobId(start);
            var prompt = "Adicionar um README com instruções de uso";
            var branch = JobScheduler.BranchName(jobId, "main");
            var integration = JobIntegrator.BranchName(jobId);

            var commit = await CommitOnBranchAsync(branch, baseCommit, "main: " + prompt, dir =>
                WriteFile(dir, "docs/USO.md", "# Uso\n\n1. Instale as dependências.\n2. Execute o programa.\n"));
            var integrationCommit = await MergeOnBranchAsync(integration, [branch], $"Integração do job {jobId[^8..]}");

            var plan = new Plan([new Subtask("main", prompt, prompt, [], [], SyntheticAcceptance, "dsh")]);

            clock.Set(start);
            await Job(jobId, JobEventTypes.JobCreated, NewJob(prompt, skipPlan: true, testCommand: null), 0);
            await Job(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, plan, [], []), 0);

            await RunSubtaskAsync(jobId, "main", "dsh", branch, [], commit, ["docs/USO.md"], 22, 0.0092m, 9_600, passed: true, null);

            await Job(jobId, JobEventTypes.IntegrationStarted, new IntegrationStarted(integration, [branch]), 1);
            await Job(jobId, JobEventTypes.IntegrationMerged, new IntegrationMerged(integration, integrationCommit), 2);
            await Job(jobId, JobEventTypes.JobCompleted,
                new JobCompleted(false, ["main"], [branch], integration, integrationCommit), 1);
            return jobId;
        }

        // (f) Escalated: a no-plan job fails, and the Capataz opens a second job that goes through the lead and delivers.
        public async Task<(string Failed, string Replanned)> EscalatedAsync(DateTimeOffset start)
        {
            var failedId = NewJobId(start);
            var prompt = "Trocar o formato de data dos relatórios para ISO 8601";
            var failedBranch = JobScheduler.BranchName(failedId, "main");
            var reason = "build_failed";

            clock.Set(start);
            await Job(failedId, JobEventTypes.JobCreated, NewJob(prompt, skipPlan: true, escalateOnFailure: true), 0);
            await Job(failedId, JobEventTypes.PlanCreated,
                new PlanCreated(1, new Plan([new Subtask("main", prompt, prompt, [], [], SyntheticAcceptance, "dsh")]), [], []), 0);
            await RunSubtaskAsync(failedId, "main", "dsh", failedBranch, [], baseCommit, ["src/Reports.cs"], 38, 0.0160m, 15_200, passed: false,
                ["Reports.cs(42,17): error CS0103: The name 'IsoFormat' does not exist in the current context", "Build FAILED."]);

            // The second job exists before job.escalated is written on the first one (as the runner does).
            var replannedId = NewId(clock.GetUtcNow().AddSeconds(2));
            var s1Branch = JobScheduler.BranchName(replannedId, "s1");
            var s2Branch = JobScheduler.BranchName(replannedId, "s2");
            var integration = JobIntegrator.BranchName(replannedId);

            var s1Commit = await CommitOnBranchAsync(s1Branch, baseCommit, "s1: Criar o formato ISO", dir =>
                WriteFile(dir, "src/IsoFormat.cs",
                    "namespace Demo;\n\npublic static class IsoFormat\n{\n    public static string Date(DateTime value) => value.ToString(\"yyyy-MM-dd\");\n}\n"));
            var s2Commit = await CommitOnBranchAsync(s2Branch, s1Branch, "s2: Usar o formato nos relatórios", dir =>
                WriteFile(dir, "src/Reports.cs",
                    "namespace Demo;\n\npublic static class Reports\n{\n    public static string Header(DateTime day) => $\"Relatório de {IsoFormat.Date(day)}\";\n}\n"));
            var integrationCommit = await MergeOnBranchAsync(integration, [s1Branch, s2Branch], $"Integração do job {replannedId[^8..]}");

            await Job(failedId, JobEventTypes.JobEscalated, new JobEscalated(replannedId, reason), 1);
            await Job(failedId, JobEventTypes.JobFailed,
                new JobFailed(JobRunner.NeedsHuman, [], JobRunner.NeedsHuman, ["Reports.cs(42,17): error CS0103", "Build FAILED."]), 0);

            var plan = new Plan(
            [
                new Subtask("s1", "Criar o formato ISO", "Criar src/IsoFormat.cs com a data em yyyy-MM-dd.",
                    ["src/IsoFormat.cs"], [], "O formato existe e compila.", "dsh"),
                new Subtask("s2", "Usar o formato nos relatórios", "Trocar a data do cabeçalho do relatório pelo formato ISO.",
                    ["src/Reports.cs"], ["s1"], "O relatório mostra a data em ISO.", "dsh"),
            ], "Duas etapas: o formato e depois o uso nos relatórios.");

            clock.Set(start.AddSeconds(90));
            await Job(replannedId, JobEventTypes.JobCreated,
                NewJob(prompt, skipPlan: false, escalatedFrom: failedId, priorFailure: $"{reason}\nReports.cs(42,17): error CS0103\nBuild FAILED."), 0);
            await Job(replannedId, JobEventTypes.PlanRequested, new PlanRequested(1, "claude", true, null), 1);
            await Job(replannedId, JobEventTypes.PlanCreated, new PlanCreated(1, plan, [],
                [new LeadUsage(new TokenUsage(2600, 0, 0, 640, 0), 0.0450m, 8800, "claude-sonnet", true)]), 9);

            await RunSubtaskAsync(replannedId, "s1", "dsh", s1Branch, [], s1Commit, ["src/IsoFormat.cs"], 25, 0.0110m, 10_400, passed: true, null);
            await RunSubtaskAsync(replannedId, "s2", "dsh", s2Branch, [s1Branch], s2Commit, ["src/Reports.cs"], 29, 0.0130m, 12_100, passed: true, null);

            await Job(replannedId, JobEventTypes.IntegrationStarted, new IntegrationStarted(integration, [s1Branch, s2Branch]), 2);
            await Job(replannedId, JobEventTypes.IntegrationMerged, new IntegrationMerged(integration, integrationCommit), 3);
            await Job(replannedId, JobEventTypes.JobVerifyStarted, new JobVerifyStarted(TestCommand, integrationCommit), 1);
            await Job(replannedId, JobEventTypes.JobVerifyFinished, new JobVerifyFinished(true, 0, false, PassingOutput), 22);
            await Job(replannedId, JobEventTypes.JobCompleted,
                new JobCompleted(false, ["s1", "s2"], [s1Branch, s2Branch], integration, integrationCommit), 1);
            return (failedId, replannedId);
        }

        // (g) Old: a job from before the activity file existed. Only the raw log of its task is there.
        public async Task<string> OldRawOnlyAsync(DateTimeOffset start)
        {
            var jobId = NewJobId(start);
            var prompt = "Ajustar a mensagem de erro do login";
            var branch = JobScheduler.BranchName(jobId, "main");
            var plan = new Plan([new Subtask("main", prompt, prompt, [], [], SyntheticAcceptance, "dsh")]);

            clock.Set(start);
            await Job(jobId, JobEventTypes.JobCreated, NewJob(prompt, skipPlan: true), 0);
            await Job(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, plan, [], []), 0);
            await RunSubtaskAsync(jobId, "main", "dsh", branch, [], baseCommit, ["src/Login.cs"], 21, 0.0090m, 8_000, passed: true, null,
                during: taskId =>
                {
                    using var c = Script(jobId, taskId, "main", ToolCallSource.Worker, "dsh", record: false);
                    c.Read("src/Login.cs");
                    c.Grep("InvalidCredentials", "src");
                    c.Edit("src/Login.cs");
                    c.Bash("dotnet build", 3000);
                });
            await Job(jobId, JobEventTypes.JobVerifyStarted, new JobVerifyStarted(TestCommand, baseCommit), 1);
            await Job(jobId, JobEventTypes.JobVerifyFinished, new JobVerifyFinished(true, 0, false, PassingOutput), 12);
            await Job(jobId, JobEventTypes.JobCompleted, new JobCompleted(false, ["main"], [branch]), 1);
            return jobId;
        }

        // (h) Big: one subtask with 2,000 recorded calls (more than the 1,000 the endpoint returns).
        public async Task<string> BigAsync(DateTimeOffset start)
        {
            var jobId = NewJobId(start);
            var prompt = "Migrar todos os controllers para o novo padrão de resposta";
            var branch = JobScheduler.BranchName(jobId, "main");
            var plan = new Plan([new Subtask("main", prompt, prompt, [], [], SyntheticAcceptance, "dsh")]);

            clock.Set(start);
            await Job(jobId, JobEventTypes.JobCreated, NewJob(prompt, skipPlan: true), 0);
            await Job(jobId, JobEventTypes.PlanCreated, new PlanCreated(1, plan, [], []), 0);
            await RunSubtaskAsync(jobId, "main", "dsh", branch, [], baseCommit, ["src/Controllers/C1.cs"], 600, 0.4200m, 900_000, passed: true, null,
                during: taskId =>
                {
                    using var c = Script(jobId, taskId, "main", ToolCallSource.Worker, "dsh");
                    for (var i = 1; i <= 2000; i++)
                    {
                        var file = $"src/Controllers/C{i % 120}.cs";
                        switch (i % 10)
                        {
                            case 0: c.Edit(file, 250); break;
                            case 4: c.Grep($"Result{i % 7}", "src/Controllers", 250); break;
                            case 7 when i % 50 == 7: c.Bash("dotnet build", 800, i % 250 == 7 ? "Exit code 1\nC1.cs(9,5): error CS1002: ; expected" : null); break;
                            case 9 when i % 100 == 9: c.Call("WebFetch", new { url = "https://learn.microsoft.com/dotnet/api" }, 300); break;
                            default: c.Read(file, 150); break;
                        }
                    }
                });
            await Job(jobId, JobEventTypes.JobVerifyStarted, new JobVerifyStarted(TestCommand, baseCommit), 1);
            await Job(jobId, JobEventTypes.JobVerifyFinished, new JobVerifyFinished(true, 0, false, PassingOutput), 30);
            await Job(jobId, JobEventTypes.JobCompleted, new JobCompleted(false, ["main"], [branch]), 1);
            return jobId;
        }

        private static readonly string[] PassingOutput =
        [
            "Passed!  - Failed:     0, Passed:    14, Skipped:     0, Total:    14, Duration: 3 s",
        ];

        private static readonly string[] FailingOutput =
        [
            "  Failed Demo.Tests.CartTests.Applies_Discount_Per_Item [14 ms]",
            "  Error Message:",
            "   Assert.Equal() Failure: Values differ",
            "   Expected: 18,90",
            "   Actual:   19,00",
            "  Stack Trace:",
            "     at Demo.Tests.CartTests.Applies_Discount_Per_Item() in CartTests.cs:line 27",
            "  Failed Demo.Tests.CouponTests.Rejects_Expired_Coupon [3 ms]",
            "Failed!  - Failed:     2, Passed:    12, Skipped:     0, Total:    14, Duration: 4 s",
            "Test Run Failed.",
        ];

        private CallScript Script(string jobId, string taskId, string subtaskId, ToolCallSource source, string worker,
            bool record = true, bool leaveOpen = false) =>
            new(paths, clock, record ? recorder : null, jobId, taskId, subtaskId, source, worker, leaveOpen);

        /// <summary>Runs one subtask; <paramref name="during"/> gets the task id once the worker started (its tool calls).</summary>
        private async Task<string> RunSubtaskAsync(
            string jobId, string subtaskId, string worker, string branch, IReadOnlyList<string> mergeBranches,
            string commit, IReadOnlyList<string> files, int workerSeconds, decimal cost, long tokens, bool passed, string[]? failure,
            Action<string>? during = null)
        {
            var taskId = NewId(clock.GetUtcNow());
            await Job(jobId, JobEventTypes.SubtaskScheduled, new SubtaskScheduled(subtaskId, taskId, worker, branch, mergeBranches), 1);
            await Task_(taskId, jobId, subtaskId, EventTypes.TaskCreated, TaskCreatedPayload(subtaskId, worker, branch, mergeBranches), 0);
            await Task_(taskId, jobId, subtaskId, EventTypes.WorktreeCreated,
                new WorktreeCreated(Path.Combine(dataRoot, "worktrees", taskId), branch, baseCommit), 1);
            await Task_(taskId, jobId, subtaskId, EventTypes.WorkerStarted, new WorkerStarted(worker), 0);
            during?.Invoke(taskId);
            await Task_(taskId, jobId, subtaskId, EventTypes.WorkerFinished,
                new WorkerFinished(0, new TokenUsage(tokens * 7 / 10, 0, 0, tokens * 3 / 10, 0), workerSeconds * 1000L, false, false,
                    "Alterações feitas.", cost), workerSeconds);
            await Task_(taskId, jobId, subtaskId, EventTypes.ChangesCommitted, new ChangesCommitted(commit, files), 1);
            await Task_(taskId, jobId, subtaskId, EventTypes.VerifyStarted, new VerifyStarted(BuildCommand, commit), 0);
            await Task_(taskId, jobId, subtaskId, EventTypes.VerifyFinished,
                new VerifyFinished(passed, passed ? 0 : 1, false, 6_000, passed ? ["Build succeeded."] : failure ?? ["Build FAILED."]), 6);
            await Task_(taskId, jobId, subtaskId, EventTypes.TaskCompleted, new TaskCompleted(passed), 0);
            return taskId;
        }

        private TaskCreated TaskCreatedPayload(string subtaskId, string worker, string branch, IReadOnlyList<string> mergeBranches) =>
            new(repo, $"Subtarefa {subtaskId}", worker, BuildCommand, 600, "HEAD", baseCommit, mergeBranches, branch);

        private JobCreated NewJob(
            string prompt, bool skipPlan, string? testCommand = TestCommand, bool escalateOnFailure = false,
            string? escalatedFrom = null, string? priorFailure = null) =>
            new(repo, prompt, testCommand, BuildCommand, ["dsh"], "HEAD", baseCommit, false, ForceClaude: false, SkipPlan: skipPlan,
                EscalateOnFailure: escalateOnFailure, EscalatedFrom: escalatedFrom, PriorFailure: priorFailure);

        private string NewJobId(DateTimeOffset at) => NewId(at);

        // UUIDv7 at the given time (distinct ids even for the same millisecond).
        private static string NewId(DateTimeOffset at) => Guid.CreateVersion7(at).ToString("N");

        private async Task Job<T>(string jobId, string type, T payload, int afterSeconds, string? subtaskId = null)
        {
            clock.Advance(TimeSpan.FromSeconds(afterSeconds));
            await store.AppendAsync(jobId, type, payload, new EventScope(jobId, subtaskId), CancellationToken.None);
        }

        private async Task Task_<T>(string taskId, string jobId, string subtaskId, string type, T payload, int afterSeconds)
        {
            clock.Advance(TimeSpan.FromSeconds(afterSeconds));
            // The first event of a task stream establishes its scope; later ones inherit it.
            if (type == EventTypes.TaskCreated)
                await store.AppendAsync(taskId, type, payload, new EventScope(jobId, subtaskId), CancellationToken.None);
            else
                await store.AppendAsync(taskId, type, payload, CancellationToken.None);
        }

        // ---- git: only creates branches in the target repository, through temporary worktrees ----

        private async Task<string> CommitOnBranchAsync(string branch, string fromRef, string message, Action<string> write)
        {
            var dir = NewWorktreeDir();
            await git.RunCheckedAsync(repo, ["worktree", "add", "-q", "-b", branch, dir, fromRef]);
            try
            {
                write(dir);
                await git.RunCheckedAsync(dir, ["add", "-A"]);
                await git.RunCheckedAsync(dir, [.. GitIdentity, "commit", "-q", "-m", message]);
                return (await git.RunCheckedAsync(dir, ["rev-parse", "HEAD"])).Trim();
            }
            finally
            {
                await RemoveWorktreeAsync(dir);
            }
        }

        private async Task<string> MergeOnBranchAsync(string branch, IReadOnlyList<string> branches, string message)
        {
            var dir = NewWorktreeDir();
            await git.RunCheckedAsync(repo, ["worktree", "add", "-q", "-b", branch, dir, baseCommit]);
            try
            {
                foreach (var b in branches)
                    await git.RunCheckedAsync(dir, [.. GitIdentity, "merge", "-q", "--no-ff", "-m", $"{message}: {b}", b]);
                return (await git.RunCheckedAsync(dir, ["rev-parse", "HEAD"])).Trim();
            }
            finally
            {
                await RemoveWorktreeAsync(dir);
            }
        }

        private string NewWorktreeDir() => Path.Combine(dataRoot, "seed-worktrees", Guid.NewGuid().ToString("N")[..12]);

        private async Task RemoveWorktreeAsync(string dir)
        {
            await git.RunAsync(repo, ["worktree", "remove", "--force", dir]);
            await git.RunAsync(repo, ["worktree", "prune"]);
        }

        private static void WriteFile(string dir, string relative, string content)
        {
            var path = Path.Combine(dir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        /// <summary>Changes the first line of an existing README.md (so the diff has a removal), or creates one.</summary>
        private static void RewriteReadme(string dir, string title)
        {
            var path = Path.Combine(dir, "README.md");
            if (!File.Exists(path))
            {
                File.WriteAllText(path, $"# {title}\n");
                return;
            }
            var lines = File.ReadAllLines(path).ToList();
            if (lines.Count == 0) lines.Add("");
            lines[0] = $"# {title}";
            File.WriteAllText(path, string.Join('\n', lines) + "\n");
        }
    }
}

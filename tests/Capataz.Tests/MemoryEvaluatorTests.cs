using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Streaming;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;

namespace Capataz.Tests;

/// <summary>Tests for <see cref="MemoryEvaluator"/>.</summary>
public sealed class MemoryEvaluatorTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly TempDir _dir = new();
    private readonly Clock _clock = new();
    private readonly InMemoryDbContextFactory _factory;
    private readonly SqliteEventStore _events;
    private readonly SqliteRepoMemoryStore _memory;
    private readonly SqliteEpisodeStore _episodes;
    private readonly MemoryEvaluator _evaluator;
    private readonly string _repo;

    public MemoryEvaluatorTests()
    {
        _factory = new InMemoryDbContextFactory(new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_dir.Path, "eval.db")};Pooling=False").Options);
        _events = new SqliteEventStore(_factory, new TaskEventHub(), _clock);
        _memory = new SqliteRepoMemoryStore(_factory);
        _episodes = new SqliteEpisodeStore(_factory);
        _evaluator = new MemoryEvaluator(_events, _memory, new SqliteMemorySearch(_factory), _episodes,
            new DataPaths(Path.Combine(_dir.Path, "data")), _clock);
        _repo = Path.Combine(_dir.Path, "loja");
    }

    public void Dispose() => _dir.Dispose();

    private async Task MigrateAsync()
    {
        await using var db = _factory.CreateDbContext();
        await TestDb.MigrateAsync(db);
    }

    private async Task JobAsync(string id, int day, string prompt, string[] files, bool chat = false)
    {
        _clock.Now = Start.AddDays(day);
        var scope = new EventScope(id, null);
        await _events.AppendAsync(id, JobEventTypes.JobCreated,
            new JobCreated(_repo, prompt, null, null, ["fake"], "HEAD", "c0ffee", false, Chat: chat), scope);
        await _events.AppendAsync(id, EventTypes.ChangesCommitted, new ChangesCommitted("abc", files), scope);
        await _episodes.UpsertAsync(new JobEpisode(id, ArmStatistics.RepoKey(_repo), null, prompt, files, "completed", true,
            [], null, "abc", _clock.Now.AddMinutes(5)), default);
    }

    [Fact]
    public async Task The_file_cases_of_the_history_give_the_recall_of_each_method()
    {
        await MigrateAsync();
        await JobAsync("j1", 1, "Ajuste o cálculo do frete em Frete.cs", ["src/Frete.cs"]);
        await JobAsync("j2", 2, "Corrija o cupom em Cupom.cs e o cálculo do frete", ["src/Cupom.cs", "src/Frete.cs"]);
        await JobAsync("j3", 3, "Melhore a tela inicial", ["src/Home.razor"]);
        await JobAsync("chat", 4, "Explique o módulo de pagamentos", ["src/Pay.cs"], chat: true);

        var init = await _evaluator.InitAsync(false, default);
        var rows = (await _evaluator.RunAsync(default))!.Rows;

        var files = init!.Set.Cases.Where(c => c.Set == "files").ToList();
        Assert.Equal(["j3", "j2", "j1"], files.Select(c => c.SourceJob));
        Assert.Equal(["none_cited", "some_cited", "all_cited"], files.Select(c => c.Category));
        Assert.Equal(6, init.Set.Cases.Count(c => c.Set == "memory" && c.Query == ""));

        (double, double) Of(string category, string method)
        {
            var row = rows.Single(r => r.Category == category && r.Method == method);
            return (row.RecallAt5, row.EmptyRate);
        }

        Assert.Equal(9, rows.Count); // the empty memory examples are skipped
        Assert.Equal((1.0, 0.0), Of("all_cited", "cited"));
        Assert.Equal((0.0, 1.0), Of("all_cited", "history"));
        Assert.Equal((1.0, 0.0), Of("all_cited", "fused"));
        Assert.Equal((0.5, 0.0), Of("some_cited", "cited"));
        Assert.Equal((0.5, 0.0), Of("some_cited", "history"));
        Assert.Equal((1.0, 0.0), Of("some_cited", "fused"));
        Assert.Equal((0.0, 1.0), Of("none_cited", "fused"));
    }

    [Fact]
    public async Task Filled_memory_examples_are_measured_and_kept_unless_forced()
    {
        await MigrateAsync();
        Assert.Null(await _evaluator.RunAsync(default));
        await _memory.AddAsync(new RepoMemoryItem(ArmStatistics.RepoKey(_repo), "negative",
            "GetUserById devolve cache antigo", ["src/Users.cs"], "j1", Start, Start.AddDays(90)), default);
        var id = "m" + Assert.Single(await _memory.ListAsync(new MemoryQuery(), default)).Id;
        var filled = new MemoryEvalSet(
        [
            new MemoryEvalCase("a", "memory", "exact_term", _repo, "GetUserById falha", [id]),
            new MemoryEvalCase("b", "memory", "no_answer", _repo, "cor do botão principal", []),
        ]);
        var json = JsonSerializer.Serialize(filled, CapatazJson.Options);
        await File.WriteAllTextAsync(_evaluator.FilePath, json);

        Assert.Null(await _evaluator.InitAsync(false, default));
        Assert.Equal(json, await File.ReadAllTextAsync(_evaluator.FilePath));

        var rows = (await _evaluator.RunAsync(default))!.Rows;
        Assert.Equal(["current", "fts", "current", "fts"], rows.Select(r => r.Method));
        Assert.All(rows.Where(r => r.Category == "exact_term"), r => Assert.Equal((1.0, 0.0), (r.RecallAt5, r.EmptyRate)));
        Assert.All(rows.Where(r => r.Category == "no_answer"), r => Assert.Equal(1.0, r.EmptyRate));

        Assert.NotNull(await _evaluator.InitAsync(true, default));
        Assert.NotEqual(json, await File.ReadAllTextAsync(_evaluator.FilePath));
    }
}

using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Memory;
using Capataz.Core.Persistence;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Capataz.Tests;

/// <summary>Tests for the job episodes: how they are built from events and stored.</summary>
public class JobEpisodeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private static TaskEvent Event<T>(int id, string type, T payload) =>
        new(id, "j1", id, type, Now.AddMinutes(id), JsonSerializer.SerializeToElement(payload, CapatazJson.Options), "j1");

    private static TaskEvent Created(bool chat = false) =>
        Event(1, JobEventTypes.JobCreated, new JobCreated(
            Path.Combine(Path.GetTempPath(), "repo"), "Corrigir o parser token=abc123456", "dotnet test", null, [],
            "HEAD", "base", false, Chat: chat));

    [Fact]
    public void A_repaired_job_becomes_an_episode_with_its_repairs_files_and_test()
    {
        var episode = JobEpisodeBuilder.Build(
        [
            Created(),
            Event(2, EventTypes.ChangesCommitted, new ChangesCommitted("c1", ["src/Parser.cs"])),
            Event(3, JobEventTypes.RepairStarted, new RepairStarted("subtask:a", 1, 1, "codex", "test_failed")),
            Event(4, JobEventTypes.RepairFinished,
                new RepairFinished("subtask:a", 1, 1, true, "codex", null, null, 10, null)),
            Event(5, EventTypes.ChangesCommitted, new ChangesCommitted("c2", ["src/Parser.cs", "tests/ParserTests.cs"])),
            Event(6, JobEventTypes.JobVerifyFinished, new JobVerifyFinished(true, 0, false, [])),
            Event(7, JobEventTypes.JobCompleted, new JobCompleted(false, [], [])),
        ]);

        Assert.NotNull(episode);
        Assert.Equal("j1", episode.JobId);
        Assert.Equal("completed", episode.Outcome);
        Assert.True(episode.TestPassed);
        Assert.Equal("c2", episode.Commit);
        Assert.Equal(["src/Parser.cs", "tests/ParserTests.cs"], episode.Files);
        Assert.Equal(["subtask:a: test_failed, rung 1 (codex) ok"], episode.Repairs);
        Assert.Contains("Resolveu:", episode.Detail);
        Assert.DoesNotContain("abc123456", episode.Request);
        Assert.Equal(Now.AddMinutes(7), episode.FinishedAt);
    }

    [Fact]
    public void There_is_no_episode_for_a_running_job_or_a_chat()
    {
        Assert.Null(JobEpisodeBuilder.Build([Created()]));
        Assert.Null(JobEpisodeBuilder.Build(
            [Created(chat: true), Event(2, JobEventTypes.JobCompleted, new JobCompleted(false, [], []))]));
    }

    [Fact]
    public async Task A_repeated_upsert_replaces_the_row_and_its_index()
    {
        using var dir = new TempDir();
        var options = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={Path.Combine(dir.Path, "episodes.db")};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(options);
        await using (var db = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(db);
        await using var store = new SqliteEpisodeStore(factory);
        var episode = new JobEpisode("j1", "repo", null, "corrigir o parser", ["src/Parser.cs"], "failed", false, [],
            null, "c1", Now);

        await store.UpsertAsync(episode, default);
        await store.UpsertAsync(episode with { Outcome = "discarded" }, default);

        var stored = await store.GetAsync("j1", default);
        Assert.Equal("discarded", stored?.Outcome);
        Assert.Equal(["src/Parser.cs"], stored!.Files);
        Assert.Equal("j1", Assert.Single(await store.KnownJobIdsAsync(default)));
        await using var check = await factory.CreateDbContextAsync();
        Assert.Equal(1, await check.JobEpisodes.CountAsync());
        foreach (var table in new[] { "search_text", "search_trigram" })
        {
#pragma warning disable EF1002 // The table name is a constant of the test.
            var refs = await check.Database.SqlQueryRaw<string>(
                $"SELECT ref AS Value FROM {table} WHERE source = 'episode'").ToListAsync();
#pragma warning restore EF1002
            Assert.Equal(["j1"], refs);
        }
    }
}

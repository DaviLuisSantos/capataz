using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Capataz.Tests;

public class AnswerSearchTests
{
    [Fact]
    public async Task Every_word_is_found_whatever_the_case_and_the_accents_once_per_job_and_newest_first()
    {
        using var dir = new TempDir();
        var db = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={Path.Combine(dir.Path, "events.db")};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(db);
        await using (var context = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(context);
        var store = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        Task SaidAsync(string job, string text) => store.AppendAsync($"{job}-{Guid.NewGuid():N}", EventTypes.WorkerFinished,
            new WorkerFinished(0, null, 1, false, false, text), new EventScope(job, "answer"));
        await SaidAsync("j1", "A migração usa o índice novo.\n\nSTATUS: complete");
        await SaidAsync("j2", new string('x', 300) + " depois a Migração do ÍNDICE terminou " + new string('y', 300));
        await SaidAsync("j2", "O índice da migração, de novo.");
        await SaidAsync("j3", "Só fala de migração.");

        var hits = await AnswerSearch.FindAsync(store, " MIGRACAO  indice ", 20, CancellationToken.None);

        Assert.Equal(["j2", "j1"], hits.Select(h => h.JobId));
        Assert.Equal("A migração usa o índice novo.", hits[1].Snippet);
        Assert.Equal("j2", Assert.Single(await AnswerSearch.FindAsync(store, "depois terminou", 20, CancellationToken.None)).JobId);
        Assert.Contains("… depois a Migração", (await AnswerSearch.FindAsync(store, "depois terminou", 20, CancellationToken.None))[0].Snippet);
        // The line for Capataz is not part of the answer, and two letters are not a search.
        Assert.Empty(await AnswerSearch.FindAsync(store, "complete", 20, CancellationToken.None));
        Assert.Empty(await AnswerSearch.FindAsync(store, "de", 20, CancellationToken.None));
    }
}

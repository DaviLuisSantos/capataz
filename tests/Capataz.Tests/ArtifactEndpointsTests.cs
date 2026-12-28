using Capataz.Core;
using Capataz.Core.Artifacts;
using Capataz.Core.Persistence;
using Capataz.Core.Streaming;
using Capataz.Server;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

public class ArtifactEndpointsTests
{
    [Fact]
    public void An_svg_is_served_as_an_attachment()
    {
        var headers = ArtifactEndpoints.ContentHeaders("image/svg+xml", "out/café logo.svg");

        Assert.Equal("attachment; filename*=UTF-8''caf%C3%A9%20logo.svg", headers["Content-Disposition"]);
    }

    [Fact]
    public void A_png_is_served_inline()
    {
        var headers = ArtifactEndpoints.ContentHeaders("image/png", "frame.png");

        Assert.StartsWith("inline;", headers["Content-Disposition"]);
    }

    [Fact]
    public void Every_response_carries_nosniff_and_the_sandbox_policy()
    {
        foreach (var (mime, name) in new (string?, string?)[] { ("video/mp4", "a.mp4"), ("text/html", "a.html"), (null, null) })
        {
            var headers = ArtifactEndpoints.ContentHeaders(mime, name);

            Assert.Equal("nosniff", headers["X-Content-Type-Options"]);
            Assert.Equal("sandbox", headers["Content-Security-Policy"]);
        }
    }

    [Fact]
    public async Task A_video_answers_a_range_request_with_206()
    {
        using var dir = new TempDir();
        var paths = new DataPaths(Path.Combine(dir.Path, "data"));
        var db = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(db);
        await using (var context = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(context);
        var events = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        var artifacts = new ArtifactStore(paths, events, Microsoft.Extensions.Options.Options.Create(new CapatazOptions()));
        var file = Path.Combine(dir.Path, "a.mp4");
        await File.WriteAllBytesAsync(file, [1, 2, 3, 4, 5, 6, 7, 8]);
        var stored = (await artifacts.StoreAsync("job", file, "a.mp4", ArtifactRoles.Final, null, null, null, CancellationToken.None))!;
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Method = HttpMethods.Get;
        http.Request.Headers.Range = "bytes=0-3";
        var body = new MemoryStream();
        http.Response.Body = body;

        var result = await ArtifactEndpoints.ContentAsync(
            stored.Id, new ArtifactEndpoints.ArtifactIndex(events), artifacts, http.Response, CancellationToken.None);
        await result.ExecuteAsync(http);

        Assert.Equal(206, http.Response.StatusCode);
        Assert.Equal("bytes 0-3/8", http.Response.Headers.ContentRange.ToString());
        Assert.Equal([1, 2, 3, 4], body.ToArray());
    }

    [Fact]
    public async Task An_unknown_id_is_not_found()
    {
        using var dir = new TempDir();
        var paths = new DataPaths(Path.Combine(dir.Path, "data"));
        var db = new DbContextOptionsBuilder<CapatazDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options;
        var factory = new PooledDbContextFactory<CapatazDbContext>(db);
        await using (var context = await factory.CreateDbContextAsync())
            await TestDb.MigrateAsync(context);
        var events = new SqliteEventStore(factory, new TaskEventHub(), TimeProvider.System);
        var artifacts = new ArtifactStore(paths, events, Microsoft.Extensions.Options.Options.Create(new CapatazOptions()));
        var response = new DefaultHttpContext().Response;

        var result = await ArtifactEndpoints.ContentAsync(
            "nope", new ArtifactEndpoints.ArtifactIndex(events), artifacts, response, CancellationToken.None);

        Assert.Equal(404, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal("nosniff", response.Headers["X-Content-Type-Options"].ToString());
    }
}

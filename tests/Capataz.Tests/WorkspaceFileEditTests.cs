using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Workspaces;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>Editing an uploaded workspace file: PUT /workspaces/{id}/files/{itemId} and the store behind it.</summary>
public class WorkspaceFileEditTests : IClassFixture<WorkspaceFileEditTests.Host>
{
    /// <summary>The TestServer has no remote address; requests carrying this header pretend to come from loopback.</summary>
    private sealed class LocalStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nxt) =>
            {
                if (context.Request.Headers.ContainsKey("X-Test-Local"))
                    context.Connection.RemoteIpAddress = IPAddress.Loopback;
                await nxt();
            });
            next(app);
        };
    }

    public sealed class Host : IDisposable
    {
        private readonly CapatazFactory _root = new();
        private readonly WebApplicationFactory<Program> _factory;

        public Host()
        {
            _factory = _root.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
                services.AddSingleton<IStartupFilter, LocalStartupFilter>()));
            Client = _factory.CreateClient();
        }

        public HttpClient Client { get; }

        public void Dispose()
        {
            Client.Dispose();
            _factory.Dispose();
            _root.Dispose();
        }
    }

    private readonly HttpClient _client;

    public WorkspaceFileEditTests(Host host) => _client = host.Client;

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add("X-Test-Local", "1");
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return await _client.SendAsync(request);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(CapatazJson.Options);

    private async Task<string> CreateWorkspaceAsync()
    {
        var response = await SendAsync(HttpMethod.Post, "/workspaces", new { name = "Edição" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await JsonAsync(response)).GetProperty("workspace").GetProperty("id").GetString()!;
    }

    private async Task<string> UploadAsync(string workspaceId, string content)
    {
        var response = await SendAsync(HttpMethod.Post, $"/workspaces/{workspaceId}/files", new { fileName = "notes.md", content });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var item = (await JsonAsync(response)).GetProperty("id").GetString();
        return $"/workspaces/{workspaceId}/files/{item}";
    }

    private async Task<(string Content, string Hash)> ReadAsync(string url)
    {
        var response = await SendAsync(HttpMethod.Get, url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await JsonAsync(response);
        return (json.GetProperty("content").GetString()!, json.GetProperty("hash").GetString()!);
    }

    [Fact]
    public async Task Edit_replaces_content_and_returns_the_new_hash()
    {
        var url = await UploadAsync(await CreateWorkspaceAsync(), "antes");
        var (content, hash) = await ReadAsync(url);
        Assert.Equal("antes", content);
        Assert.Equal(WorkspaceFileStore.HashText("antes"), hash);

        var response = await SendAsync(HttpMethod.Put, url, new { content = "depois, com acentuação", expectedHash = hash });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var newHash = (await JsonAsync(response)).GetProperty("hash").GetString();
        Assert.Equal(("depois, com acentuação", newHash!), await ReadAsync(url));
    }

    [Fact]
    public async Task Stale_hash_yields_409_and_keeps_the_file()
    {
        var url = await UploadAsync(await CreateWorkspaceAsync(), "v1");
        var (_, hash) = await ReadAsync(url);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Put, url, new { content = "v2", expectedHash = hash })).StatusCode);

        var response = await SendAsync(HttpMethod.Put, url, new { content = "v3", expectedHash = hash });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("v2", (await ReadAsync(url)).Content);
    }

    [Fact]
    public async Task Missing_fields_and_oversized_content_are_rejected()
    {
        var url = await UploadAsync(await CreateWorkspaceAsync(), "pequeno");
        var (_, hash) = await ReadAsync(url);

        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Put, url, new { expectedHash = hash })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Put, url, new { content = "x" })).StatusCode);
        var big = new string('a', 524_289);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(HttpMethod.Put, url, new { content = big, expectedHash = hash })).StatusCode);

        Assert.Equal("pequeno", (await ReadAsync(url)).Content);
    }

    [Fact]
    public async Task Items_that_are_not_files_and_unknown_items_yield_404()
    {
        var workspaceId = await CreateWorkspaceAsync();
        var created = await SendAsync(HttpMethod.Post, $"/workspaces/{workspaceId}/context",
            new { kind = "note", label = "Nota", value = "texto" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var noteId = (await JsonAsync(created)).GetProperty("id").GetString();
        var body = new { content = "novo", expectedHash = WorkspaceFileStore.HashText("texto") };

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Put, $"/workspaces/{workspaceId}/files/{noteId}", body)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Put, $"/workspaces/{workspaceId}/files/nope", body)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Put, $"/workspaces/nope/files/{noteId}", body)).StatusCode);
        Assert.Equal("texto", (await ReadAsync($"/workspaces/{workspaceId}/files/{noteId}")).Content);
    }

    private static WorkspaceFileStore CreateStore(string root, long maxTotalBytes = 5_242_880) =>
        new(new DataPaths(root), Options.Create(new CapatazOptions
        {
            Workspaces = new WorkspaceOptions { MaxUploadedFileBytes = 1024, MaxWorkspaceFilesBytes = maxTotalBytes },
        }));

    [Theory]
    [InlineData("../outside.md")]
    [InlineData("..")]
    [InlineData("sub/file.md")]
    public async Task Names_outside_the_workspace_folder_are_refused(string storedName)
    {
        using var dir = new TempDir("capataz-edit");
        var outside = Path.Combine(dir.Path, "workspace-files", "outside.md");
        Directory.CreateDirectory(Path.Combine(dir.Path, "workspace-files", "ws"));
        await File.WriteAllTextAsync(outside, "intacto");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            CreateStore(dir.Path).UpdateTextFileAsync("ws", storedName, "novo", WorkspaceFileStore.HashText("intacto")));

        Assert.Equal("intacto", await File.ReadAllTextAsync(outside));
    }

    [Fact]
    public async Task Total_limit_counts_the_replaced_file_only_once()
    {
        using var dir = new TempDir("capataz-edit");
        var store = CreateStore(dir.Path, maxTotalBytes: 10);
        var name = await store.SaveTextFileAsync("ws", "a.md", "12345678");

        var update = await store.UpdateTextFileAsync("ws", name, "1234567890", WorkspaceFileStore.HashText("12345678"));
        Assert.Equal(WorkspaceFileUpdateStatus.Updated, update.Status);

        await Assert.ThrowsAsync<ArgumentException>(() => store.UpdateTextFileAsync("ws", name, "12345678901", update.Hash!));
        Assert.Equal("1234567890", await store.ReadTextFileAsync("ws", name));
    }

    [Fact]
    public async Task Interrupted_write_leaves_the_original_whole_and_no_temporary_file()
    {
        using var dir = new TempDir("capataz-edit");
        var store = CreateStore(dir.Path);
        var name = await store.SaveTextFileAsync("ws", "a.md", "original");
        var folder = Path.Combine(dir.Path, "workspace-files", "ws");
        var hash = WorkspaceFileStore.HashText("original");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.UpdateTextFileAsync("ws", name, "novo", hash, cancelled.Token));

        // On Windows an open handle without delete sharing makes the final replace fail, after the temporary file exists.
        if (OperatingSystem.IsWindows())
        {
            using var held = new FileStream(Path.Combine(folder, name), FileMode.Open, FileAccess.Read, FileShare.Read);
            var error = await Record.ExceptionAsync(() => store.UpdateTextFileAsync("ws", name, "novo", hash));
            Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        }

        Assert.Equal("original", await store.ReadTextFileAsync("ws", name));
        Assert.Equal([name], Directory.GetFiles(folder).Select(Path.GetFileName));
    }
}

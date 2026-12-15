using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>GET /ui/pending: how many files of a working tree have changes that are not committed.</summary>
public class PendingChangesTests : IClassFixture<PendingChangesTests.Host>
{
    public sealed class Host : IDisposable
    {
        public CapatazFactory Factory { get; } = new();
        public HttpClient Client { get; }
        public Host() => Client = Factory.CreateClient();
        public void Dispose() => Factory.Dispose();
    }

    private readonly HttpClient _client;

    public PendingChangesTests(Host host) => _client = host.Client;

    private async Task<int> CountAsync(string path)
    {
        var response = await _client.GetAsync($"/ui/pending?path={Uri.EscapeDataString(path)}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("count").GetInt32();
    }

    [Fact]
    public async Task A_clean_repository_has_nothing_pending()
    {
        using var repo = await TempGitRepo.CreateAsync();
        Assert.Equal(0, await CountAsync(repo.Path));
    }

    [Fact]
    public async Task A_modified_file_is_pending()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "README.md"), "# edited\n");
        Assert.Equal(1, await CountAsync(repo.Path));
    }

    [Fact]
    public async Task A_new_file_is_pending()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "new.txt"), "new\n");
        Assert.Equal(1, await CountAsync(repo.Path));
    }

    [Fact]
    public async Task A_folder_that_is_not_a_repository_has_nothing_pending()
    {
        using var dir = new TempDir();
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "a.txt"), "a\n");
        Assert.Equal(0, await CountAsync(dir.Path));
        Assert.Equal(0, await CountAsync(Path.Combine(dir.Path, "missing")));
    }

    [Fact]
    public async Task Without_a_path_it_is_a_400()
    {
        var response = await _client.GetAsync("/ui/pending");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}

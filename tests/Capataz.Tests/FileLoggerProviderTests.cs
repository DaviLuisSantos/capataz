using Capataz.Server;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging;

namespace Capataz.Tests;

public sealed class FileLoggerProviderTests
{
    [Fact]
    public void Writes_a_line_with_timestamp_level_and_category()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "logs", "server.log");
        using (var provider = new FileLoggerProvider(path))
            provider.CreateLogger("Capataz.Test").LogWarning("job {Id} failed", 7);

        var line = Assert.Single(File.ReadAllLines(path));
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z WARNING Capataz\.Test: job 7 failed$", line);
    }

    [Fact]
    public void Rotates_past_the_limit_keeping_one_old_file()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "server.log");
        using (var provider = new FileLoggerProvider(path, maxBytes: 100))
        {
            var logger = provider.CreateLogger("Test");
            // Each line is longer than half the limit, so every new one rotates.
            foreach (var name in new[] { "first", "second", "third" })
                logger.LogInformation("{Name} {Padding}", name, new string('x', 40));
        }

        Assert.Contains("third", Assert.Single(File.ReadAllLines(path)));
        Assert.Contains("second", Assert.Single(File.ReadAllLines(path + ".1")));
        Assert.Equal(2, Directory.GetFiles(dir.Path).Length);
    }

    [Fact]
    public void Writes_the_exception_after_the_message()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "server.log");
        using (var provider = new FileLoggerProvider(path))
            provider.CreateLogger("Test").LogError(new InvalidOperationException("boom"), "request failed");

        var text = File.ReadAllText(path);
        Assert.Contains("ERROR Test: request failed", text);
        Assert.Contains("System.InvalidOperationException: boom", text);
    }
}

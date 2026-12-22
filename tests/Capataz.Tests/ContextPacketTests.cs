using Capataz.Core;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

public sealed class ContextPacketTests
{
    private static readonly HashSet<string> NothingStale = [];

    private static Subtask Sub(string[] files, params string[] context) =>
        new("A", "Title", "Desc", files, [], "it works", "dsh", ContextFiles: context);

    private static Func<string, CancellationToken, Task<string?>> Read(Dictionary<string, string> files, List<string>? asked = null) =>
        (path, _) =>
        {
            asked?.Add(path);
            return Task.FromResult(files.GetValueOrDefault(path));
        };

    [Fact]
    public async Task Files_come_first_with_line_numbers_then_context_files()
    {
        var files = new Dictionary<string, string> { ["src/a.cs"] = "class A;\nint x;\n", ["src/b.cs"] = "class B;" };

        var packet = await ContextPacket.BuildAsync(
            Sub(["src/a.cs", "src/new.cs"], "src/b.cs"), Read(files), NothingStale,
            "src: a.cs, b.cs\nother: c.cs", new ContextPacketOptions(), CancellationToken.None);

        Assert.NotNull(packet);
        Assert.Contains("1| class A;\n2| int x;", packet);
        Assert.True(packet.IndexOf("### src/a.cs", StringComparison.Ordinal) < packet.IndexOf("### src/b.cs", StringComparison.Ordinal));
        Assert.DoesNotContain("src/new.cs", packet);
        Assert.Contains("src: a.cs, b.cs", packet);
        Assert.DoesNotContain("other: c.cs", packet);
    }

    [Fact]
    public async Task The_packet_never_exceeds_the_budget()
    {
        var big = string.Concat(Enumerable.Repeat(new string('x', 99) + "\n", 200));
        var files = new Dictionary<string, string> { ["a.cs"] = big, ["b.cs"] = big, ["c.cs"] = big };
        var options = new ContextPacketOptions { MaxChars = 32000, MaxFileChars = 12000 };

        var packet = await ContextPacket.BuildAsync(
            Sub(["a.cs", "b.cs", "c.cs"]), Read(files), NothingStale, null, options, CancellationToken.None);

        Assert.NotNull(packet);
        Assert.True(packet.Length <= 32000, $"{packet.Length}");
        Assert.Contains("...[truncated: ", packet);
        Assert.DoesNotContain("### c.cs", packet);
        Assert.Contains("Not included (read them if you need them):\n- c.cs", packet);
    }

    [Fact]
    public async Task Unsafe_and_binary_paths_are_skipped()
    {
        var asked = new List<string>();
        var files = new Dictionary<string, string> { ["logo.dat"] = "ab\0cd", ["ok.cs"] = "class Ok;" };

        var packet = await ContextPacket.BuildAsync(
            Sub(["../secret.txt", @"C:\x.txt", "logo.dat", "ok.cs"]), Read(files, asked), NothingStale, null,
            new ContextPacketOptions(), CancellationToken.None);

        Assert.Equal(["logo.dat", "ok.cs"], asked);
        Assert.NotNull(packet);
        Assert.DoesNotContain("secret.txt", packet);
        Assert.DoesNotContain("x.txt", packet);
        Assert.DoesNotContain("logo.dat", packet);
    }

    [Fact]
    public async Task A_file_a_dependency_changes_is_named_not_copied()
    {
        var files = new Dictionary<string, string> { ["src/a.cs"] = "class Old;" };

        var packet = await ContextPacket.BuildAsync(
            Sub(["src/a.cs"]), Read(files), new HashSet<string> { "src/" }, null, new ContextPacketOptions(), CancellationToken.None);

        Assert.NotNull(packet);
        Assert.Contains("- src/a.cs (changed by a subtask yours depends on: read it from your working copy)", packet);
        Assert.DoesNotContain("class Old;", packet);
    }

    [Fact]
    public async Task Nothing_to_show_gives_null()
    {
        var packet = await ContextPacket.BuildAsync(
            Sub(["src/new.cs"]), Read(new()), NothingStale, "src: a.cs", new ContextPacketOptions(), CancellationToken.None);

        Assert.Null(packet);
    }
}

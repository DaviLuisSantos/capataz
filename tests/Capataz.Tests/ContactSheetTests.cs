using Capataz.Core;
using Capataz.Core.Media;
using Capataz.Core.Processes;

namespace Capataz.Tests;

public class ContactSheetTests
{
    [Fact]
    public async Task The_sheet_command_tiles_the_images_in_columns()
    {
        var runner = new RecordingRunner();
        var sheet = new ContactSheet(runner, Microsoft.Extensions.Options.Options.Create(new CapatazOptions()));
        var images = Enumerable.Range(1, 5).Select(i => ($"frame{i}.jpg", $"s{i}: 0.{i}s")).ToList();

        var built = await sheet.BuildAsync(images, Path.Combine(Path.GetTempPath(), "sheet.jpg"), 3, 1200, CancellationToken.None);

        Assert.True(built);
        Assert.Equal(5, runner.Arguments.Count(a => a == "-i"));
        var graph = runner.Arguments[runner.Arguments.ToList().IndexOf("-filter_complex") + 1];
        Assert.Contains("scale=400:400", graph);
        Assert.Contains("text='s1  0.1s'", graph);
        Assert.Contains("concat=n=5:v=1:a=0,tile=3x2", graph);
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1080, 1920)]
    public async Task The_frames_of_a_film_keep_their_shape_and_get_an_outline(int width, int height)
    {
        var runner = new RecordingRunner();
        var sheet = new ContactSheet(runner, Microsoft.Extensions.Options.Options.Create(new CapatazOptions()));
        var images = Enumerable.Range(1, 5).Select(i => ($"frame{i}.jpg", $"s{i}")).ToList();

        await sheet.BuildAsync(images, Path.Combine(Path.GetTempPath(), "sheet.jpg"), 3, 1200, CancellationToken.None, (width, height));

        var graph = runner.Arguments[runner.Arguments.ToList().IndexOf("-filter_complex") + 1];
        var frame = System.Text.RegularExpressions.Regex.Match(graph, @"scale=(\d+):(\d+),");
        var cell = System.Text.RegularExpressions.Regex.Match(graph, @"pad=(\d+):(\d+):8:\d+:color=0x404040");
        Assert.Equal((double)width / height, double.Parse(frame.Groups[1].Value) / double.Parse(frame.Groups[2].Value), 0.02);
        Assert.InRange(int.Parse(cell.Groups[1].Value) * 3, 1, 1200);
        Assert.InRange(int.Parse(cell.Groups[2].Value) * 2, 1, 1200);
    }

    private sealed class RecordingRunner : ICommandRunner
    {
        public IReadOnlyList<string> Arguments { get; private set; } = [];

        public Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory,
            TimeSpan timeout, CancellationToken ct)
        {
            Arguments = arguments;
            return Task.FromResult(new CommandResult(0, false, false, TimeSpan.Zero, "", ""));
        }
    }
}

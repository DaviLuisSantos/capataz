using System.ComponentModel;
using Capataz.Core;
using Capataz.Core.Media;
using Capataz.Core.Processes;

namespace Capataz.Tests;

public class MediaProbeTests
{
    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "media", name));

    private static CommandResult Ok(string stdout = "", string stderr = "") => new(0, false, false, TimeSpan.Zero, stdout, stderr);

    private static MediaProbe Probe(Func<string, CommandResult> run) =>
        new(new FakeRunner(run), Microsoft.Extensions.Options.Options.Create(new CapatazOptions()));

    [Fact]
    public async Task A_video_one_second_short_is_blocking()
    {
        var probe = Probe(program => program == "ffprobe" ? Ok(stdout: Fixture("ffprobe.json")) : Ok());

        var findings = await probe.InspectAsync("video.mp4", new MediaExpectation(10, 1920, 1080, 30, true), CancellationToken.None);

        var finding = Assert.Single(findings);
        Assert.Equal(("blocking", "duration"), (finding.Severity, finding.Rule));
    }

    [Fact]
    public async Task Black_and_freeze_lines_of_ffmpeg_become_findings()
    {
        var probe = Probe(program => program == "ffprobe"
            ? Ok(stdout: Fixture("ffprobe.json"))
            : Ok(stderr: Fixture("ffmpeg-scan.txt")));

        var findings = await probe.InspectAsync("video.mp4", new MediaExpectation(9, 1920, 1080, 30, true), CancellationToken.None);

        Assert.Equal(
            [("blocking", "black_start", 0d), ("blocking", "black", 3d), ("warning", "freeze", 5.5), ("warning", "silence", 6d)],
            findings.Where(f => f.TimeSeconds is not null).Select(f => (f.Severity, f.Rule, f.TimeSeconds!.Value)));
        Assert.Equal("loudness", Assert.Single(findings, f => f.TimeSeconds is null).Rule);
    }

    [Fact]
    public async Task A_missing_ffprobe_is_a_warning_not_a_failure()
    {
        var probe = Probe(_ => throw new Win32Exception("not found"));

        var findings = await probe.InspectAsync("video.mp4", new MediaExpectation(10, 1920, 1080, 30, false), CancellationToken.None);

        var finding = Assert.Single(findings);
        Assert.Equal(("warning", "probe_unavailable"), (finding.Severity, finding.Rule));
    }

    private sealed class FakeRunner(Func<string, CommandResult> run) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory,
            TimeSpan timeout, CancellationToken ct) => Task.FromResult(run(fileName));
    }
}

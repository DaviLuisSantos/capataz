using Capataz.Core.Workers;

namespace Capataz.Tests;

public class WorkerHandoffLimitTests
{
    [Fact]
    public void Only_the_five_task_lines_closest_to_the_status_are_read()
    {
        var report = WorkerStatus.Parse(
            "TASK: first task\nTASK: second task\nTASK: third task\nTASK: fourth task\nTASK: fifth task\nTASK: sixth task\nSTATUS: complete");

        Assert.Equal("TASK: first task", report.Message);
        Assert.Equal(["second task", "third task", "fourth task", "fifth task", "sixth task"], report.Handoff!.Tasks);
    }
}

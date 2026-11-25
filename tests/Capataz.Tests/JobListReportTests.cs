using Capataz.Cli;
using Capataz.Core.Api;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class JobListReportTests
{
    [Fact]
    public void JobList_MarksAPartialDelivery()
    {
        var job = new JobSummary("a", JobStatus.Completed, "/r", "p", 0m, 0, DateTimeOffset.UtcNow, true, Partial: "the rest");
        var w = new StringWriter();
        Reports.WriteJobList(w, [job]);
        Assert.Contains(" partial ", w.ToString());
    }

    [Fact]
    public void JobList_KeepsFullPromptAndAlignsColumns()
    {
        var p1 = string.Concat(Enumerable.Repeat("add a very long feature description ", 6)).Trim();
        var p2 = string.Concat(Enumerable.Repeat("fix another long bug in the module ", 5)).Trim();
        var jobs = new[]
        {
            new JobSummary(new string('a', 32), JobStatus.Completed, "/r", p1, 0.1234m, 1000, DateTimeOffset.UtcNow, true),
            new JobSummary(new string('b', 32), JobStatus.Failed, "/r", p2, 0m, 2000, DateTimeOffset.UtcNow, true),
        };
        var w = new StringWriter();
        Reports.WriteJobList(w, jobs);
        var lines = w.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal(3, lines.Length);
        Assert.EndsWith(p1, lines[1]);
        Assert.EndsWith(p2, lines[2]);
        var col = lines[0].IndexOf("STATUS", StringComparison.Ordinal);
        Assert.Equal(33, col);
        Assert.Equal(col, lines[1].IndexOf(Reports.StatusName(JobStatus.Completed), StringComparison.Ordinal));
        Assert.Equal(col, lines[2].IndexOf(Reports.StatusName(JobStatus.Failed), StringComparison.Ordinal));
    }
}

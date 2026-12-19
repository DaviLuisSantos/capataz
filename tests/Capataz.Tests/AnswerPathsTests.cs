using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class AnswerPathsTests
{
    private const string Worktree = @"C:\Users\x\AppData\Local\Capataz\qworktrees\3d9a90bf2313";

    [Theory]
    [InlineData("[calc.py:5](file:///C:/Users/x/AppData/Local/Capataz/qworktrees/3d9a90bf2313/calc.py#L5)", "[calc.py:5](file:///D:/Meus%20Projetos/app/calc.py#L5)")]
    [InlineData(@"veja `c:\users\x\AppData\Local\Capataz\qworktrees\3d9a90bf2313\src\a.cs:7`", @"veja `D:\Meus Projetos\app\src\a.cs:7`")]
    [InlineData("em C:/Users/x/AppData/Local/Capataz/qworktrees/3d9a90bf2313.", "em D:/Meus Projetos/app.")]
    [InlineData(@"C:\Users\x\AppData\Local\Capataz\qworktrees\3d9a90bf23139\a.cs", @"C:\Users\x\AppData\Local\Capataz\qworktrees\3d9a90bf23139\a.cs")]
    [InlineData("calc.py:5", "calc.py:5")]
    public void Paths_of_the_worktree_point_into_the_repository(string answer, string expected) =>
        Assert.Equal(expected, AnswerPaths.InRepo(answer, [Worktree], @"D:\Meus Projetos\app"));

    [Fact]
    public void The_job_state_cites_the_repository_and_the_events_stay_as_recorded()
    {
        var at = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        TaskEvent Event(int seq, string taskId, string type, object payload) =>
            new(seq, taskId, seq, type, at, JsonSerializer.SerializeToElement(payload, CapatazJson.Options), "job", taskId == "job" ? null : "main");

        var state = JobProjection.Fold(
        [
            Event(1, "job", JobEventTypes.JobCreated, new JobCreated(@"D:\app", "Q?", null, null, ["fake"], "main", "abc", false, Question: true)),
            Event(2, "t", EventTypes.WorktreeCreated, new WorktreeCreated(Worktree, "b", "abc")),
            Event(3, "t", EventTypes.WorkerFinished, new WorkerFinished(0, null, 1, false, false, $@"Em {Worktree}\calc.py:5.")),
        ], at);

        Assert.Equal(@"Em D:\app\calc.py:5.", state.Answer);
    }
}

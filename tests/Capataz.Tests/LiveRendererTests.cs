using System.Text.Json;
using Capataz.Cli;
using Capataz.Core.Events;

namespace Capataz.Tests;

public class LiveRendererTests
{
    private static SseFrame Frame(string type, string data)
    {
        using var doc = JsonDocument.Parse($$"""{"jobId":"j1","taskId":"t1","subtaskId":"s1","type":"{{type}}","data":{{data}}}""");
        return new SseFrame(null, type, doc.RootElement.Clone());
    }

    private static string Render(string type, string data)
    {
        var output = new StringWriter();
        new LiveRenderer(output, live: true).Render(Frame(type, data));
        return output.ToString();
    }

    [Theory]
    [InlineData("""{"step":12,"tool":"read","target":"scripts/status.ts","scope":null,"description":null}""", "s1 passo 12 - lendo scripts/status.ts |")]
    [InlineData("""{"step":2,"tool":"grep","target":"TODO","scope":"src"}""", "s1 passo 2 - buscando \"TODO\" em src |")]
    [InlineData("""{"tool":"glob","target":"**/*.cs"}""", "s1 listando **/*.cs |")]
    [InlineData("""{"step":3,"tool":"pwsh","target":"git log","description":"Ver historico"}""", "s1 passo 3 - Ver historico |")]
    [InlineData("""{"step":4,"tool":"bash","target":"ls","description":null}""", "s1 passo 4 - executando comando |")]
    [InlineData("""{"step":5,"tool":"todo_write"}""", "s1 passo 5 - todo_write |")]
    public void Worker_activity_updates_the_status_line(string data, string expected) =>
        Assert.Contains(expected, Render(EventTypes.WorkerActivity, data));

    [Fact]
    public void Job_created_shows_the_decision_line()
    {
        using var doc = JsonDocument.Parse("""{"type":"job.created","payload":{"baseRef":"HEAD","decision":{"question":false,"worker":"codex","model":null,"effort":"high","plan":true,"reason":"r","source":"haiku"}}}""");
        var output = new StringWriter();

        new LiveRenderer(output, live: false).Render(new SseFrame("1", JobEventTypes.JobCreated, doc.RootElement.Clone()));

        Assert.Equal("alteração · codex high · plano", output.ToString().TrimEnd());
    }

    [Fact]
    public void A_partial_subtask_says_what_is_left()
    {
        using var doc = JsonDocument.Parse("""{"subtaskId":"s1","type":"task.completed","payload":{"approved":true,"partial":"items 2 and 3"}}""");
        var output = new StringWriter();

        new LiveRenderer(output, live: false).Render(new SseFrame("1", EventTypes.TaskCompleted, doc.RootElement.Clone()));

        Assert.Equal("[s1] done: approved (partial: items 2 and 3)", output.ToString().TrimEnd());
    }

    [Fact]
    public void Worker_output_is_ignored() =>
        Assert.Empty(Render(EventTypes.WorkerOutput, """{"stream":"stdout","line":"x"}"""));
}

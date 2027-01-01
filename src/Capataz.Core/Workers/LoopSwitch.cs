using System.Text.Json;
using Capataz.Core.Processes;

namespace Capataz.Core.Workers;

/// <summary>
/// A worker with several models takes the one that repeats itself out of the run and goes on with the next. It says so in a
/// line of its output, before the call that would end the run, so that <see cref="StuckDetector"/> counts the new model alone.
/// Each model leaves at most once: when the last one loops, the run ends as stuck.
/// </summary>
internal static class LoopSwitch
{
    private const string Start = "{\"type\":\"model_switched\",";

    /// <summary>What the model that loops is told once, before it is taken out.</summary>
    public const string Warning = "You just made this same call and got this same result. Do something else.";

    /// <summary>What the next model is told about the calls it finds in the conversation or the folder.</summary>
    public const string Notice = "The previous model was stopped because it kept repeating the same tool calls without progress. "
        + "Do not repeat them. Keep the valid work already in the files, take another approach and finish the task.";

    /// <summary>The answer to the other calls of a turn that looped: the model that made them is out.</summary>
    public const string NotRun = "Not run: the model that asked for it was stopped.";

    public static OutputLine Line(string from) =>
        new(OutputStream.StdOut, JsonSerializer.Serialize(new { type = "model_switched", reason = WorkerFailures.Stuck, from }));

    public static bool Is(OutputLine line) =>
        line.Stream == OutputStream.StdOut && line.Text.StartsWith(Start, StringComparison.Ordinal);
}

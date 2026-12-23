namespace Capataz.Core;

/// <summary>Questions a running worker asks whoever created its job.</summary>
public sealed class WorkerQuestionOptions
{
    /// <summary>Lets a worker ask a question while it runs.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Seconds a question waits for an answer before the worker goes on without it.</summary>
    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>Gives the worker the Capataz MCP server, through which it asks.</summary>
    public bool InjectCapatazMcp { get; set; } = false;
}

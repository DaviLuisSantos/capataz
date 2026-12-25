namespace Capataz.Core;

/// <summary>The Agent2Agent (A2A) protocol endpoints.</summary>
public sealed class A2aOptions
{
    /// <summary>Serves the agent card and the A2A task operations; off by default.</summary>
    public bool Enabled { get; set; }

    /// <summary>Public address written in the agent card; null/empty = the address of the request.</summary>
    public string? PublicUrl { get; set; }
}

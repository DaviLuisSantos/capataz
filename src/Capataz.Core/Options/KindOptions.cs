using Capataz.Core.Contracts;

namespace Capataz.Core;

/// <summary>What the workers of each kind of delivery may use. Jobs of code have no entry: nothing changes for them.</summary>
public sealed class KindSetOptions
{
    public KindOptions Motion { get; set; } = new();
    public KindOptions Document { get; set; } = new();
    public KindOptions General { get; set; } = new();

    /// <summary>The options of a kind; null for code.</summary>
    public KindOptions? For(string? kind) => JobKinds.Normalize(kind) switch
    {
        JobKinds.Motion => Motion,
        JobKinds.Document => Document,
        JobKinds.General => General,
        _ => null,
    };
}

public sealed class KindOptions
{
    public const string Open = "open", Allowlist = "allowlist";

    /// <summary>allowlist: the worker only runs the commands listed; open: any command, as in jobs of code.</summary>
    public string CommandPolicy { get; set; } = Allowlist;

    /// <summary>Beginnings of the commands the worker may run, such as ffprobe; empty = none.</summary>
    public List<string> Commands { get; set; } = [];

    /// <summary>MCP servers the workers may receive, among those the workspace or the job already uses; empty = none.</summary>
    public List<string> McpServers { get; set; } = [];
}

namespace Capataz.Core;

/// <summary>Restricts the processes of the workers.</summary>
public sealed class SandboxOptions
{
    /// <summary>off: no restriction. os: the restriction the operating system offers.</summary>
    public string Mode { get; set; } = "off";

    /// <summary>Folders a sandboxed worker may write to, besides its worktree.</summary>
    public List<string> WritablePaths { get; set; } = ["~/.dsh", "~/.copilot", "~/.gemini", "~/.antigravity"];

    /// <summary>Folders a sandboxed worker may not read.</summary>
    public List<string> HiddenPaths { get; set; } = ["~/.ssh", "~/.aws", "~/.azure", "~/.gnupg", "~/.kube", "~/.docker"];

    /// <summary>
    /// Whether a sandboxed worker reaches the network. Off (Linux only), it only works with a model that runs inside the
    /// sandbox: one in the cloud, or a server on this machine, is out of reach.
    /// </summary>
    public bool Network { get; set; } = true;

    /// <summary>Secret variables a sandboxed worker inherits anyway.</summary>
    public List<string> KeepVariables { get; set; } = [];
}

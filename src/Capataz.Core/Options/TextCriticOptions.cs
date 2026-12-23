namespace Capataz.Core;

/// <summary>The review of jobs that deliver text: a second model reads it against the request.</summary>
public sealed class TextCriticOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>gemini, openrouter, codex, claude, ollama, dsh or an OpenAI-compatible one.</summary>
    public string Provider { get; set; } = "gemini";

    /// <summary>Used when <see cref="Provider"/> cannot serve.</summary>
    public string FallbackProvider { get; set; } = "claude";

    /// <summary>Model of the review; empty = the provider's default.</summary>
    public string Model { get; set; } = "";

    /// <summary>Most characters of the request, the files and the sources sent to the model; past it, the longest are cut first.</summary>
    public int MaxInputChars { get; set; } = 80_000;

    public int TimeoutSeconds { get; set; } = 120;
}

namespace Capataz.Core;

/// <summary>The visual review of jobs that render something: a second model looks at stills of the delivery.</summary>
public sealed class VisualCriticOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>A provider that accepts images: gemini, openrouter, codex, claude or an OpenAI-compatible one.</summary>
    public string Provider { get; set; } = "gemini";

    /// <summary>Used when <see cref="Provider"/> cannot serve.</summary>
    public string FallbackProvider { get; set; } = "claude";

    /// <summary>Model of the review; empty = the provider's default.</summary>
    public string Model { get; set; } = "";

    /// <summary>Largest side of the image sent to the model, in pixels.</summary>
    public int MaxImagePx { get; set; } = 1568;

    public int TimeoutSeconds { get; set; } = 120;
}

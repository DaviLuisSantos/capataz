using Capataz.Core.Media;

namespace Capataz.Core.Kinds.Engines;

/// <summary>What an engine renders: the composition id, the entry file of the project and the composition's size.</summary>
/// <param name="OpenGl">The OpenGL renderer the browser needs (Remotion's <c>--gl</c>); null = the engine's default.</param>
public sealed record MotionProject(string Composition, string Entry, int Width = 0, int Height = 0,
    double? Fps = null, int? DurationInFrames = null, string? PropsFile = null, TimelineScene? Preview = null,
    string? OpenGl = null);

/// <summary>Builds the verification stages of a motion project for one engine.</summary>
public interface IMotionEngine
{
    string Name { get; }

    /// <param name="samples">The frames to render as stills.</param>
    /// <param name="scale">Size of the stills relative to the video.</param>
    IReadOnlyList<CheckStage> Stages(MotionProject project, IReadOnlyList<FrameSample> samples, double scale);

    /// <summary>
    /// The commands, run in order in the project's folder, that turn <c>narration/script.md</c> into
    /// <c>narration/voice.wav</c> and <c>narration/words.json</c>.
    /// </summary>
    IReadOnlyList<NarrationCommand> NarrationCommands(string voice, string language);
}

/// <summary>One program to run, without a shell.</summary>
public sealed record NarrationCommand(string FileName, IReadOnlyList<string> Arguments, int TimeoutSeconds);

/// <summary>Both engines narrate with the HyperFrames CLI; only the way it is called differs.</summary>
internal static class HyperFramesNarration
{
    // The first run downloads the voice and the transcription models.
    private const int ModelTimeoutSeconds = 900;
    private const int ScriptTimeoutSeconds = 60;
    private const string SpeechFile = "narration/speech.txt";

    // The anchors and comments of the script are not to be spoken.
    private const string WriteSpeech =
        "const fs=require('fs');" +
        "fs.writeFileSync('" + SpeechFile + "',fs.readFileSync('narration/script.md','utf8').split('\\n')" +
        @".map(l=>l.trim()).filter(l=>l&&!l.startsWith('#')).map(l=>l.replace(/^\[[^\]]*\]\s*/,'')).join('\n'))";

    // The transcription always writes transcript.json.
    private const string KeepWords =
        "const fs=require('fs');" +
        "fs.renameSync('narration/transcript.json','narration/words.json');" +
        "fs.rmSync('" + SpeechFile + "',{force:true})";

    /// <param name="npx">The arguments of <c>npx</c> that name the CLI.</param>
    public static IReadOnlyList<NarrationCommand> Commands(string[] npx, string voice, string language)
    {
        var tag = language.Trim().ToLowerInvariant().Replace('_', '-');
        var spoken = tag.Split('-')[0];
        // The synthesis takes a locale and the transcription a bare language.
        var locale = spoken switch
        {
            "pt" => "pt-br",
            "en" => tag == "en-gb" ? "en-gb" : "en-us",
            "fr" => "fr-fr",
            _ => spoken,
        };

        return
        [
            new("node", ["-e", WriteSpeech], ScriptTimeoutSeconds),
            new("npx",
                [.. npx, "tts", "--text-file", SpeechFile, "--output", "narration/voice.wav", "--voice", voice, "--lang", locale],
                ModelTimeoutSeconds),
            new("npx", [.. npx, "transcribe", "narration/voice.wav", "--language", spoken, "--dir", "narration"],
                ModelTimeoutSeconds),
            new("node", ["-e", KeepWords], ScriptTimeoutSeconds),
        ];
    }
}

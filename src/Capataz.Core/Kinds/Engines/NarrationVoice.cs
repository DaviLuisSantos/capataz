using System.ComponentModel;
using Capataz.Core.Processes;

namespace Capataz.Core.Kinds.Engines;

/// <summary>What <c>hyperframes tts</c> needs on this machine: Python 3 with the voice packages, looked for as it does.</summary>
public static class NarrationVoice
{
    /// <summary>What to run when the voice is missing.</summary>
    public const string Install = "pip install kokoro-onnx soundfile";

    /// <summary>What <see cref="MissingAsync"/> finds missing. The clients translate it: change the texts there too.</summary>
    public const string Packages = "the Python packages kokoro-onnx and soundfile";

    /// <inheritdoc cref="Packages"/>
    public const string Python = "Python 3 with the packages kokoro-onnx and soundfile";

    /// <summary>What a job that cannot be narrated says.</summary>
    /// <param name="missing">What <see cref="MissingAsync"/> found.</param>
    public static string Message(string missing) =>
        $"narration cannot be made: this machine is missing {missing}. Run: {Install} (or point HYPERFRAMES_PYTHON at a venv python that has them)";

    private const string PythonVariable = "HYPERFRAMES_PYTHON";

    // Without importing them, which takes seconds. The other exit codes are those of a Python that does not work.
    private const int PackagesMissing = 3;
    private const string Probe =
        "import importlib.util as u,sys; sys.exit(2 if sys.version_info[0]<3 else 0 if u.find_spec('kokoro_onnx') and u.find_spec('soundfile') else 3)";

    /// <summary>What is missing, <see cref="Packages"/> or <see cref="Python"/>; null when a voice can be made.</summary>
    public static async Task<string?> MissingAsync(ICommandRunner commands, string folder, CancellationToken ct)
    {
        foreach (var python in new[] { Environment.GetEnvironmentVariable(PythonVariable), "python3", "python" })
        {
            if (string.IsNullOrWhiteSpace(python))
                continue;
            CommandResult result;
            try
            {
                result = await commands.RunAsync(python, ["-c", Probe], folder, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
            {
                continue;
            }
            ct.ThrowIfCancellationRequested();
            // A slow machine is no proof that something is missing: the narration itself will tell.
            if (result.ExitCode == 0 || result.TimedOut)
                return null;
            if (result.ExitCode == PackagesMissing)
                return Packages;
        }
        return Python;
    }
}

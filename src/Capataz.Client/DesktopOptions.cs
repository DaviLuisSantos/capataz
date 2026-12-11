namespace Capataz.Client;

/// <summary>
/// Command line of capataz-desktop.exe: <c>--capataz &lt;path&gt;</c> (the capataz executable that serves),
/// <c>--hotkey &lt;keys&gt;</c> (default <see cref="HotkeyBinding.Default"/>, or CAPATAZ_DESKTOP_HOTKEY; "off" disables),
/// <c>--job &lt;id&gt;</c> (open that job), <c>--tray</c> (start in the tray, window hidden), <c>--quit</c> (close the
/// running instance), <c>--devtools</c> (or CAPATAZ_DESKTOP_DEVTOOLS=1; asks for the developer tools),
/// <c>--new-task</c> (start a new task), <c>--focus-needs</c> (go to the job that needs you).
/// CAPATAZ_URL picks the server, as for the CLI.
/// </summary>
public sealed record DesktopOptions
{
    public string? CapatazExe { get; init; }
    public Uri BaseUri { get; init; } = new(StatusClient.DefaultUrl);
    public HotkeyBinding? Hotkey { get; init; }
    public string? JobId { get; init; }
    public bool StartInTray { get; init; }
    public bool Quit { get; init; }
    public bool DevTools { get; init; }
    public bool NewTask { get; init; }
    public bool FocusNeeds { get; init; }

    public static DesktopOptions Parse(IReadOnlyList<string> args, Func<string, string?> env, out string? error)
    {
        error = null;
        string? exe = null, hotkey = null, job = null;
        var tray = false;
        var quit = false;
        var devTools = env("CAPATAZ_DESKTOP_DEVTOOLS") == "1";
        var newTask = false;
        var focusNeeds = false;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            string? Next()
            {
                if (i + 1 < args.Count) return args[++i];
                return null;
            }
            switch (a)
            {
                case "--capataz": exe = Next() ?? Missing(ref error, a); break;
                case "--hotkey": hotkey = Next() ?? Missing(ref error, a); break;
                case "--job": job = Next() ?? Missing(ref error, a); break;
                case "--tray": tray = true; break;
                case "--quit": quit = true; break;
                case "--devtools": devTools = true; break;
                case "--new-task": newTask = true; break;
                case "--focus-needs": focusNeeds = true; break;
                default: error ??= $"Unknown argument '{a}'."; break;
            }
        }

        hotkey ??= env("CAPATAZ_DESKTOP_HOTKEY") ?? HotkeyBinding.Default;
        if (!HotkeyBinding.TryParse(hotkey, out var binding, out var hotkeyError))
        {
            error ??= hotkeyError;
            HotkeyBinding.TryParse(HotkeyBinding.Default, out binding, out _);
        }

        return new DesktopOptions
        {
            CapatazExe = string.IsNullOrWhiteSpace(exe) ? null : exe,
            BaseUri = StatusClient.ResolveBaseUri(env("CAPATAZ_URL")),
            Hotkey = binding,
            JobId = string.IsNullOrWhiteSpace(job) ? null : job.Trim(),
            StartInTray = tray,
            Quit = quit,
            DevTools = devTools,
            NewTask = newTask,
            FocusNeeds = focusNeeds,
        };
    }

    private static string? Missing(ref string? error, string option)
    {
        error ??= $"Option '{option}' needs a value.";
        return null;
    }

    /// <summary>The URL the window opens: the Web UI, on the job's thread when one is given (store.ts restoreLayout).</summary>
    public static string UiUrl(Uri baseUri, string? jobId) =>
        jobId is null ? baseUri.ToString() : baseUri + "#/job/" + Uri.EscapeDataString(jobId);

    /// <summary>
    /// The capataz executable to run <c>serve</c> with: the explicit one, else capataz(.exe) next to the desktop exe.
    /// Null when none exists.
    /// </summary>
    public static string? FindCapatazExe(string? explicitPath, string baseDirectory, Func<string, bool> exists)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return exists(explicitPath) ? explicitPath : null;
        foreach (var name in new[] { "capataz.exe", "capataz" })
        {
            var candidate = Path.Combine(baseDirectory, name);
            if (exists(candidate)) return candidate;
        }
        return null;
    }
}

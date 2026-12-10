using Capataz.Client;

namespace Capataz.Desktop;

internal static class Program
{
    private const string MutexName = @"Local\Capataz.Desktop";
    internal const string ShowEventName = @"Local\Capataz.Desktop.Show";

    /// <summary>Per-user folder of the desktop app: WebView2 profile and the hand-off file of a second instance.</summary>
    internal static string DataFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create),
        "Capataz", "desktop");

    /// <summary>Where a second instance leaves the job to open before waking the first one.</summary>
    internal static string ActivationFile => Path.Combine(DataFolder, "activate.txt");

    /// <summary>Written to <see cref="ActivationFile"/> by <c>--quit</c>: the running instance exits.</summary>
    internal const string QuitMarker = ":quit";

    [STAThread]
    private static int Main(string[] args)
    {
        var options = DesktopOptions.Parse(args, Environment.GetEnvironmentVariable, out var error);

        // One window per user: a second start wakes the first (and hands it the job to open, if any).
        using var mutex = new Mutex(initiallyOwned: true, MutexName, out var first);
        if (!first)
        {
            try
            {
                Directory.CreateDirectory(DataFolder);
                File.WriteAllText(ActivationFile, options.Quit ? QuitMarker : options.JobId ?? "");
                using var show = EventWaitHandle.OpenExisting(ShowEventName);
                show.Set();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
            {
                // The first instance is still starting or closing: nothing to wake.
            }
            return 0;
        }

        if (options.Quit) return 0; // nothing running to close

        ApplicationConfiguration.Initialize();
        if (error is not null)
            MessageBox.Show(error + "\n\nThe defaults are used.", "Capataz", MessageBoxButtons.OK, MessageBoxIcon.Warning);

        using var form = new MainForm(options);
        Application.Run(form);
        return 0;
    }
}

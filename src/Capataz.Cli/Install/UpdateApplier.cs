using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Capataz.Client;
using Capataz.Client.I18n;

namespace Capataz.Cli.Install;

/// <summary>What the detached updater (<c>update --apply-detached</c>) is asked to do.</summary>
public sealed record UpdateRequest(
    string InstallDir, string DataDirectory, string ServerUrl, string Channel,
    string? Version, bool Rollback, bool Force, string? PackageFile);

/// <summary>
/// Applies an update from a release package in a process that is not the server: downloads and verifies the package,
/// stops the desktop and the server, swaps the files (<see cref="PackageInstaller"/>), starts again and waits for /health.
/// Writes the same status file and log as <c>Update-Capataz.ps1</c> (<see cref="Updater.StatusPath"/>, <see cref="Updater.LogPath"/>).
/// </summary>
public static class UpdateApplier
{
    public const int Done = 0, Failed = 1, Cancelled = 3;

    public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DesktopTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>The arguments after <c>update</c> that make the copied executable run this request (<c>--apply-detached</c> first).</summary>
    public static IReadOnlyList<string> Arguments(UpdateRequest r)
    {
        var args = new List<string>
        {
            "update", "--apply-detached", "--install-dir", r.InstallDir, "--data-dir", r.DataDirectory,
            "--url", r.ServerUrl, "--channel", r.Channel,
        };
        if (!string.IsNullOrWhiteSpace(r.Version)) { args.Add("--version"); args.Add(r.Version); }
        if (r.Rollback) args.Add("--rollback");
        if (r.Force) args.Add("--force");
        if (!string.IsNullOrWhiteSpace(r.PackageFile)) { args.Add("--package-file"); args.Add(r.PackageFile); }
        return args;
    }

    /// <summary>Entry of <c>--apply-detached</c>: real feed (GitHub), this executable's version.</summary>
    public static async Task<int> RunAsync(UpdateRequest r, CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Capataz-Update");
        return await RunAsync(r, new ReleaseFeed(http), CurrentVersion.Get(), ct).ConfigureAwait(false);
    }

    /// <summary>Same, with the feed and the version this process runs given (tests use a fake feed).</summary>
    public static async Task<int> RunAsync(UpdateRequest r, ReleaseFeed feed, string currentVersion, CancellationToken ct)
    {
        var status = new Status(r);
        try
        {
            return await ApplyAsync(r, feed, currentVersion, status, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            status.Set("failed", Texts.T("cli-reports.updateApplier.failed", ("error", ex.Message)));
            return Failed;
        }
    }

    private static async Task<int> ApplyAsync(UpdateRequest r, ReleaseFeed feed, string currentVersion, Status status, CancellationToken ct)
    {
        var installDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.InstallDir));
        var url = r.ServerUrl.TrimEnd('/');
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var installer = new PackageInstaller(installDir);

        string? package = r.PackageFile;
        string? newVersion = null;
        string? downloadDir = null;
        try
        {
            // Checked before anything is stopped: a rollback with nothing to go back to must leave the server running.
            if (r.Rollback && !installer.HasPrevious)
            {
                status.Set("failed", Texts.T("cli-reports.updateApplier.noPrevious"));
                return Failed;
            }

            if (!r.Rollback && package is null)
            {
                status.Set("downloading", Texts.T("cli-reports.updateApplier.searching", ("channel", r.Channel)));
                var release = string.IsNullOrWhiteSpace(r.Version)
                    ? await feed.LatestAsync(r.Channel, ct).ConfigureAwait(false)
                    : await feed.ByVersionAsync(r.Version, ct).ConfigureAwait(false);
                if (release is null)
                {
                    status.Set("failed", Texts.T("cli-reports.updateApplier.noRelease"));
                    return Failed;
                }
                var already = string.IsNullOrWhiteSpace(r.Version)
                    ? SemVersion.Compare(release.Version, currentVersion) <= 0
                    : SemVersion.Compare(release.Version, currentVersion) == 0;
                if (already && !r.Force)
                {
                    status.Set("done", Texts.T("cli-reports.updateApplier.upToDate", ("current", currentVersion), ("latest", release.Version)));
                    return Done;
                }

                var rid = CurrentRid();
                var asset = release.Assets.FirstOrDefault(a => string.Equals(a.Rid, rid, StringComparison.OrdinalIgnoreCase));
                if (asset is null)
                {
                    status.Set("failed", Texts.T("cli-reports.updateApplier.noPackage", ("version", release.Version), ("rid", rid)));
                    return Failed;
                }
                downloadDir = Path.Combine(Path.GetTempPath(), "capataz-download-" + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture));
                Directory.CreateDirectory(downloadDir);
                package = Path.Combine(downloadDir, asset.Name);
                status.Set("downloading", Texts.T("cli-reports.updateApplier.downloading", ("name", asset.Name)));
                await feed.DownloadAsync(asset, package, ct).ConfigureAwait(false);
                newVersion = release.Version;
            }

            var health = await TryHealthAsync(http, url, ct).ConfigureAwait(false);
            if (health is not null && !r.Force)
            {
                var running = await RunningJobsAsync(http, url, ct).ConfigureAwait(false);
                if (running > 0)
                {
                    status.Set("cancelled",
                        Texts.T("cli-reports.updateApplier.runningJobs", ("count", running)));
                    return Cancelled;
                }
            }

            var desktops = DesktopProcesses(installDir);
            var hadDesktop = desktops.Count > 0;
            if (hadDesktop)
            {
                status.Set("stopping", Texts.T("cli-reports.updateApplier.closingDesktop"));
                var desktopExe = Path.Combine(installDir, DesktopName);
                if (File.Exists(desktopExe))
                    ServerBootstrap.StartDetached(desktopExe, ["--quit"], installDir);
                await WaitExitAsync(desktops, DesktopTimeout, ct).ConfigureAwait(false);
            }
            if (health is not null)
            {
                status.Set("stopping", Texts.T("cli-reports.updateApplier.stoppingServer", ("pid", health.Pid)));
                try { using var _ = await http.PostAsync(url + "/admin/stop", null, ct).ConfigureAwait(false); }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested) { }
                if (health.Pid is { } pid)
                    await WaitExitAsync(ProcessesById(pid), StopTimeout, ct).ConfigureAwait(false);
                if (await TryHealthAsync(http, url, ct).ConfigureAwait(false) is not null)
                {
                    status.Set("failed", Texts.T("cli-reports.updateApplier.serverDidNotStop"));
                    return Failed;
                }
            }

            var from = health?.Version ?? currentVersion;
            var wasRunning = health is not null || hadDesktop;
            InstallResult result;
            try
            {
                if (r.Rollback)
                {
                    status.Set("installing", Texts.T("cli-reports.updateApplier.rollingBack"));
                    result = installer.Rollback(r.DataDirectory);
                }
                else
                {
                    status.Set("installing", Texts.T("cli-reports.updateApplier.installing", ("package", Path.GetFileName(package)), ("dir", installDir)));
                    result = installer.Install(package!, from, r.DataDirectory, newVersion);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The installer undoes its own swap; bring back what was running before the update stopped it.
                if (wasRunning)
                    await StartAsync(http, url, installDir, hadDesktop, ct).ConfigureAwait(false);
                status.Set("failed", Texts.T("cli-reports.updateApplier.installFailed", ("error", ex.Message)));
                return Failed;
            }
            UserEnvironment.SetDisplayVersion(installDir, result.ToVersion);

            status.Set("starting", Texts.T(hadDesktop ? "cli-reports.updateApplier.openingDesktop" : "cli-reports.updateApplier.startingServer"));
            var started = await StartAsync(http, url, installDir, hadDesktop, ct).ConfigureAwait(false);
            if (started is ServerStartResult.LaunchFailed or ServerStartResult.TimedOut)
            {
                status.Set("failed", Texts.T("cli-reports.updateApplier.noAnswer", ("url", url), ("seconds", $"{StartTimeout.TotalSeconds:0}"), ("version", result.ToVersion)));
                return Failed;
            }

            installer.CleanupOld();
            var now = await TryHealthAsync(http, url, ct).ConfigureAwait(false);
            status.Set("done", Texts.T("cli-reports.updateApplier.running", ("version", now?.Version ?? result.ToVersion), ("pid", now?.Pid), ("url", url)));
            return Done;
        }
        finally
        {
            if (downloadDir is not null)
                try { Directory.Delete(downloadDir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Starts the desktop (which starts the server) when it was open, else <c>capataz serve</c>, and waits for /health.</summary>
    private static Task<ServerStartResult> StartAsync(HttpClient http, string url, string installDir, bool desktop, CancellationToken ct)
    {
        var exe = Path.Combine(installDir, OperatingSystem.IsWindows() ? "capataz.exe" : "capataz");
        var desktopPath = Path.Combine(installDir, DesktopName);
        return ServerBootstrap.EnsureAsync(
            async c => await TryHealthAsync(http, url, c).ConfigureAwait(false) is not null,
            _ => Task.FromResult(desktop && File.Exists(desktopPath)
                ? ServerBootstrap.StartDetached(desktopPath, ["--tray"], installDir)
                : ServerBootstrap.StartDetached(exe, ["serve"], installDir)),
            StartTimeout, PollInterval, ct);
    }

    private static string DesktopName =>OperatingSystem.IsWindows() ? "capataz-desktop.exe" : "capataz-desktop";

    private static string CurrentRid() =>
        (OperatingSystem.IsWindows() ? "win-x64" : OperatingSystem.IsMacOS() ? "osx-" : "linux-")
        + (OperatingSystem.IsWindows() ? "" : RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant());

    private sealed record Health(int? Pid, string? Version);

    private static async Task<Health?> TryHealthAsync(HttpClient http, string url, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(url + "/health", ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new Health(null, null);
            int? pid = root.TryGetProperty("pid", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : null;
            var version = root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return new Health(pid, version);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException
            || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    private static async Task<int> RunningJobsAsync(HttpClient http, string url, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(url + "/jobs", ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return 0;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return 0;
            return doc.RootElement.EnumerateArray().Count(j =>
                j.ValueKind == JsonValueKind.Object && j.TryGetProperty("id", out _)
                && !(j.TryGetProperty("isTerminal", out var t) && t.ValueKind == JsonValueKind.True));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException
            || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return 0;
        }
    }

    /// <summary>The capataz-desktop processes running from <paramref name="installDir"/> (the caller disposes them).</summary>
    internal static List<Process> DesktopProcesses(string installDir)
    {
        var result = new List<Process>();
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(DesktopName)))
        {
            try
            {
                var file = p.MainModule?.FileName;
                if (file is not null && string.Equals(Path.GetDirectoryName(file), installDir, StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(p);
                    continue;
                }
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            p.Dispose();
        }
        return result;
    }

    private static List<Process> ProcessesById(int pid)
    {
        try { return [Process.GetProcessById(pid)]; }
        catch (ArgumentException) { return []; }
    }

    private static async Task WaitExitAsync(List<Process> processes, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        foreach (var p in processes)
        {
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (InvalidOperationException) { }
            p.Dispose();
        }
    }

    private sealed class Status(UpdateRequest request)
    {
        private readonly string _startedAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);

        public void Set(string phase, string message)
        {
            var log = Updater.LogPath(request.DataDirectory);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(log)!);
                File.AppendAllText(log, $"{DateTime.UtcNow:o} [{phase}] {message}{Environment.NewLine}");
                var doc = new Dictionary<string, object?>
                {
                    ["phase"] = phase,
                    ["message"] = message,
                    ["pid"] = Environment.ProcessId,
                    ["repo"] = "",
                    ["installDir"] = request.InstallDir,
                    ["startedAt"] = _startedAt,
                    ["updatedAt"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                    ["log"] = log,
                };
                File.WriteAllText(Updater.StatusPath(request.DataDirectory), JsonSerializer.Serialize(doc));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

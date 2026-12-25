using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using Capataz.Core.Config;
using Capataz.Core.Processes;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Verification;

/// <summary>Something that went wrong in a page. <paramref name="Kind"/>: console | exception | http | network | page.</summary>
public sealed record BrowserProblem(string Kind, string Message);

/// <param name="Screenshot">The PNG of the window; null when none could be taken.</param>
public sealed record BrowserPage(VisualCheck Check, string? Screenshot, IReadOnlyList<BrowserProblem> Problems);

/// <param name="Failure">Why the check could not run, in whole or in part; it says nothing about the delivery.</param>
public sealed record BrowserReport(IReadOnlyList<BrowserPage> Pages, string? Failure = null);

/// <summary>What the events of one page say went wrong in it.</summary>
public sealed class BrowserPageEvents
{
    private const int MaxProblems = 20, MaxChars = 500;

    private readonly object _lock = new();
    private readonly Dictionary<string, string> _requests = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private readonly List<BrowserProblem> _problems = [];
    private readonly TaskCompletionSource _load = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _lastActivity = Environment.TickCount64;

    /// <summary>Completes when the page fires its load event.</summary>
    public Task Load => _load.Task;

    public IReadOnlyList<BrowserProblem> Problems
    {
        get
        {
            lock (_lock)
                return [.. _problems];
        }
    }

    /// <summary>Whether no request is open and nothing happened for <paramref name="quiet"/>.</summary>
    public bool Idle(TimeSpan quiet)
    {
        lock (_lock)
            return _pending.Count == 0 && Environment.TickCount64 - _lastActivity >= quiet.TotalMilliseconds;
    }

    public void Add(string kind, string message)
    {
        message = message.Trim();
        if (message.Length > MaxChars)
            message = message[..MaxChars];
        var problem = new BrowserProblem(kind, message);
        lock (_lock)
        {
            if (_problems.Count < MaxProblems && !_problems.Contains(problem))
                _problems.Add(problem);
        }
    }

    public void Handle(string method, JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
            return;
        lock (_lock)
            _lastActivity = Environment.TickCount64;

        switch (method)
        {
            case "Page.loadEventFired":
                _load.TrySetResult();
                break;

            case "Runtime.consoleAPICalled" when Text(parameters, "type") is "error" or "assert":
                var said = parameters.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Array
                    ? string.Join(' ', args.EnumerateArray().Select(Argument))
                    : "";
                Add("console", said.Length > 0 ? said : "console.error");
                break;

            case "Runtime.exceptionThrown" when parameters.TryGetProperty("exceptionDetails", out var details):
                var thrown = details.TryGetProperty("exception", out var exception)
                    ? Text(exception, "description") ?? Argument(exception)
                    : null;
                Add("exception", thrown is { Length: > 0 } ? thrown : Text(details, "text") ?? "uncaught exception");
                break;

            case "Network.requestWillBeSent" when Text(parameters, "requestId") is { } sent:
                lock (_lock)
                {
                    _requests[sent] = parameters.TryGetProperty("request", out var request) ? Text(request, "url") ?? "" : "";
                    _pending.Add(sent);
                }
                break;

            case "Network.responseReceived" when parameters.TryGetProperty("response", out var response):
                if (response.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Number
                    && status.GetDouble() >= 400 && Text(response, "url") is { } address && !IsFavicon(address))
                    Add("http", string.Create(CultureInfo.InvariantCulture, $"{(int)status.GetDouble()} {address}"));
                break;

            case "Network.loadingFinished" when Text(parameters, "requestId") is { } finished:
                lock (_lock)
                    _pending.Remove(finished);
                break;

            case "Network.loadingFailed" when Text(parameters, "requestId") is { } failed:
                string url;
                lock (_lock)
                {
                    _pending.Remove(failed);
                    url = _requests.GetValueOrDefault(failed, "");
                }
                // A cancelled request is the page changing its mind; an empty error response is already an "http" problem.
                var error = Text(parameters, "errorText") ?? "request failed";
                var cancelled = parameters.TryGetProperty("canceled", out var flag) && flag.ValueKind == JsonValueKind.True;
                if (!cancelled && error != "net::ERR_HTTP_RESPONSE_CODE_FAILURE" && !IsFavicon(url))
                    Add("network", $"{error} {url}");
                break;
        }
    }

    // A browser asks for it on its own: a page without one is no defect.
    private static bool IsFavicon(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var address) && address.AbsolutePath.EndsWith("/favicon.ico", StringComparison.OrdinalIgnoreCase);

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string Argument(JsonElement argument)
    {
        if (argument.ValueKind != JsonValueKind.Object)
            return "";
        if (argument.TryGetProperty("value", out var value))
            return value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();
        return Text(argument, "description") ?? Text(argument, "unserializableValue") ?? Text(argument, "type") ?? "";
    }
}

/// <summary>
/// Starts the preview of a delivery and opens its pages in the Edge or Chrome of this machine, headless, over the DevTools
/// protocol: a screenshot of each and what went wrong in it. Both processes and the browser profile are gone when it returns,
/// cancelled or not.
/// </summary>
public sealed class BrowserCheckRunner(IOptions<CapatazOptions> options)
{
    private const int MaxChecks = 10;

    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(3), Quiet = TimeSpan.FromMilliseconds(500),
        CloseTime = TimeSpan.FromSeconds(3);

    private static readonly string[] Names =
        ["msedge", "microsoft-edge", "microsoft-edge-stable", "google-chrome", "google-chrome-stable", "chrome", "chromium", "chromium-browser"];

    /// <summary>The configured browser, or else the first Edge or Chrome found; null when there is none.</summary>
    public string? FindBrowser()
    {
        if (options.Value.BrowserChecks.Executable is { Length: > 0 } configured)
            return File.Exists(configured) ? configured : ExecutableResolver.Resolve(configured);

        return Locations().FirstOrDefault(File.Exists)
            ?? Names.Select(ExecutableResolver.Resolve).FirstOrDefault(path => path is not null);
    }

    public static bool IsLoopback(Uri url) => (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps) && url.IsLoopback;

    /// <summary>The address of a check's path; null when it leaves the server of the preview.</summary>
    public static Uri? Address(Uri preview, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == "/")
            return preview;
        return Uri.TryCreate(preview, path, out var address) && address.Scheme == preview.Scheme && address.Authority == preview.Authority
            ? address
            : null;
    }

    /// <param name="previewCommand">Run by the shell in <paramref name="worktree"/>; <c>{port}</c> becomes a free port.</param>
    /// <param name="checks">The pages to open; none = the preview address itself.</param>
    /// <param name="outputFolder">Where the screenshots go.</param>
    public async Task<BrowserReport> RunAsync(string worktree, string previewCommand, string previewUrl, IReadOnlyList<VisualCheck>? checks,
        string outputFolder, CancellationToken ct)
    {
        try
        {
            var port = FreePort().ToString(CultureInfo.InvariantCulture);
            var address = previewUrl.Replace("{port}", port, StringComparison.Ordinal);
            if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || !IsLoopback(url))
                return Failed($"previewUrl must be an http address of this machine (localhost), not '{previewUrl}'");
            if (FindBrowser() is not { } browser)
                return Failed("no Edge or Chrome found on this machine; set BrowserChecks:Executable");
            // Another server on that port is not the delivery: it would be checked in its place.
            if (!previewUrl.Contains("{port}", StringComparison.Ordinal) && PortInUse(url.Port))
                return Failed($"port {url.Port} is already in use; use {{port}} in previewCommand and previewUrl");

            var command = previewCommand.Replace("{port}", port, StringComparison.Ordinal);
            var tail = new Queue<string>();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var preview = ProcessRunner.RunAsync(Shell.Command(command, worktree, ToolEnvironment.Clean),
                line =>
                {
                    lock (tail)
                    {
                        tail.Enqueue(line.Text);
                        if (tail.Count > 10)
                            tail.Dequeue();
                    }
                    return ValueTask.CompletedTask;
                },
                timeout: null, stop.Token);
            try
            {
                if (await WaitForAsync(url, preview, ct).ConfigureAwait(false) is { } problem)
                {
                    lock (tail)
                        return Failed(string.Join('\n', tail.Prepend(problem)));
                }

                IReadOnlyList<VisualCheck> pages = checks is { Count: > 0 } ? [.. checks.Take(MaxChecks)] : [new VisualCheck()];
                return await BrowseAsync(browser, url, pages, outputFolder, ct).ConfigureAwait(false);
            }
            finally
            {
                await StopAsync(stop, preview).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return Failed($"the browser check could not run: {ex.Message}");
        }

        static BrowserReport Failed(string why) => new([], why);
    }

    /// <summary>Waits until the address answers, with any status; otherwise, why it never did.</summary>
    private async Task<string?> WaitForAsync(Uri url, Task<ProcessResult> preview, CancellationToken ct)
    {
        using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
        // The address is of this machine, where a development server signs its own certificate.
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };

        var seconds = Math.Max(1, options.Value.BrowserChecks.StartTimeoutSeconds);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            while (true)
            {
                try
                {
                    using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                    return null;
                }
                catch (HttpRequestException)
                {
                    // Not listening yet.
                }

                if (preview.IsCompleted)
                    return $"the preview command ended before {url} answered";
                await Task.Delay(200, limit.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return $"{url} did not answer in {seconds} s";
        }
    }

    private async Task<BrowserReport> BrowseAsync(string executable, Uri url, IReadOnlyList<VisualCheck> checks, string output,
        CancellationToken ct)
    {
        var profile = Path.Combine(Path.GetTempPath(), "capataz-browser-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(profile);
        using var stop = new CancellationTokenSource();
        Task<ProcessResult>? process = null;
        CdpClient? cdp = null;
        var done = new List<BrowserPage>();
        try
        {
            var spec = new ProcessSpec
            {
                FileName = executable,
                Arguments = Arguments(profile),
                WorkingDirectory = Path.GetTempPath(),
                Environment = ToolEnvironment.Clean,
            };
            process = ProcessRunner.RunAsync(spec, null, null, stop.Token);

            var sessions = new ConcurrentDictionary<string, BrowserPageEvents>(StringComparer.Ordinal);
            using (var start = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                start.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, options.Value.BrowserChecks.StartTimeoutSeconds)));
                var endpoint = await EndpointAsync(profile, process, start.Token).ConfigureAwait(false);
                cdp = await CdpClient.ConnectAsync(endpoint, (method, session, parameters) =>
                {
                    if (session is not null && sessions.TryGetValue(session, out var events))
                        events.Handle(method, parameters);
                }, start.Token).ConfigureAwait(false);
            }

            for (var i = 0; i < checks.Count; i++)
                done.Add(await PageAsync(cdp, sessions, url, checks[i], i, output, ct).ConfigureAwait(false));
            return new BrowserReport(done);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is CdpException or OperationCanceledException or WebSocketException or IOException or Win32Exception
                or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return new BrowserReport(done, ex is OperationCanceledException
                ? "the browser did not answer in time"
                : $"the browser failed: {ex.Message}");
        }
        finally
        {
            if (cdp is not null && process is not null)
                await CloseAsync(cdp, process).ConfigureAwait(false);
            if (process is not null)
                await StopAsync(stop, process).ConfigureAwait(false);
            await DeleteAsync(profile).ConfigureAwait(false);
        }
    }

    private async Task<BrowserPage> PageAsync(CdpClient cdp, ConcurrentDictionary<string, BrowserPageEvents> sessions, Uri url,
        VisualCheck check, int index, string output, CancellationToken ct)
    {
        if (Address(url, check.Path) is not { } address)
            return new BrowserPage(check, null, [new BrowserProblem("page", $"'{check.Path}' is not an address of the preview")]);

        var seconds = Math.Max(1, options.Value.BrowserChecks.PageTimeoutSeconds);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));

        var created = await cdp.SendAsync("Target.createTarget", new { url = "about:blank" }, ct: limit.Token).ConfigureAwait(false);
        var target = created.GetProperty("targetId").GetString()!;
        var attached = await cdp.SendAsync("Target.attachToTarget", new { targetId = target, flatten = true }, ct: limit.Token)
            .ConfigureAwait(false);
        var session = attached.GetProperty("sessionId").GetString()!;
        var events = new BrowserPageEvents();
        sessions[session] = events;

        foreach (var domain in new[] { "Page.enable", "Runtime.enable", "Network.enable", "Page.bringToFront" })
            await cdp.SendAsync(domain, null, session, limit.Token).ConfigureAwait(false);
        await cdp.SendAsync("Emulation.setDeviceMetricsOverride", new
        {
            width = Math.Clamp(check.Width, 200, 3840),
            height = Math.Clamp(check.Height, 200, 4000),
            deviceScaleFactor = 1,
            mobile = false,
        }, session, limit.Token).ConfigureAwait(false);

        try
        {
            var navigated = await cdp.SendAsync("Page.navigate", new { url = address.AbsoluteUri }, session, limit.Token)
                .ConfigureAwait(false);
            if (navigated.TryGetProperty("errorText", out var error) && error.GetString() is { Length: > 0 } text)
            {
                if (text != "net::ERR_HTTP_RESPONSE_CODE_FAILURE")
                    events.Add("network", $"{text} {address.AbsoluteUri}");
            }
            else
            {
                await events.Load.WaitAsync(limit.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            events.Add("page", $"{address.AbsoluteUri} did not finish loading in {seconds} s");
        }

        // What a page does right after loading counts too; one that never goes quiet is not waited for.
        var settled = Stopwatch.StartNew();
        while (settled.Elapsed < Settle && !events.Idle(Quiet))
            await Task.Delay(100, ct).ConfigureAwait(false);

        string? screenshot = null;
        using var shot = CancellationTokenSource.CreateLinkedTokenSource(ct);
        shot.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            var captured = await cdp.SendAsync("Page.captureScreenshot", new { format = "png" }, session, shot.Token)
                .ConfigureAwait(false);
            Directory.CreateDirectory(output);
            screenshot = Path.Combine(output, FileName(check, index));
            await File.WriteAllBytesAsync(screenshot, Convert.FromBase64String(captured.GetProperty("data").GetString()!), ct)
                .ConfigureAwait(false);
            await cdp.SendAsync("Target.closeTarget", new { targetId = target }, ct: shot.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            events.Add("page", $"no screenshot of {address.AbsoluteUri} in {seconds} s");
        }

        sessions.TryRemove(session, out _);
        return new BrowserPage(check, screenshot, events.Problems);
    }

    private static string FileName(VisualCheck check, int index)
    {
        var name = string.IsNullOrWhiteSpace(check.Name) ? check.Path : check.Name;
        var safe = string.Concat((name ?? "").Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-')).Trim('-');
        if (safe.Length > 40)
            safe = safe[..40];
        return string.Create(CultureInfo.InvariantCulture, $"{index + 1}-{(safe.Length > 0 ? safe : "page")}.png");
    }

    private static List<string> Arguments(string profile)
    {
        List<string> arguments =
        [
            "--headless=new", "--remote-debugging-port=0", $"--user-data-dir={profile}", "--no-first-run",
            "--no-default-browser-check", "--disable-extensions", "--disable-background-networking", "--disable-component-update",
            "--disable-sync", "--disable-gpu", "--mute-audio", "--hide-scrollbars", "--allow-insecure-localhost",
        ];
        // Chrome refuses to start as root with its sandbox, which is how it runs in containers.
        if (OperatingSystem.IsLinux() && Environment.IsPrivilegedProcess)
            arguments.Add("--no-sandbox");
        arguments.Add("about:blank");
        return arguments;
    }

    /// <summary>The address of the DevTools connection, which the browser writes in its profile once it listens.</summary>
    private static async Task<Uri> EndpointAsync(string profile, Task<ProcessResult> browser, CancellationToken ct)
    {
        var file = Path.Combine(profile, "DevToolsActivePort");
        while (true)
        {
            try
            {
                if (File.Exists(file)
                    && await File.ReadAllLinesAsync(file, ct).ConfigureAwait(false) is [var port, var path, ..]
                    && int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                    && path.StartsWith('/'))
                    return new Uri(string.Create(CultureInfo.InvariantCulture, $"ws://127.0.0.1:{number}{path}"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still being written.
            }

            // A launcher that hands over to another process exits with 0: only a failure ends the wait.
            if (browser.IsCompleted && (await browser.ConfigureAwait(false)).ExitCode != 0)
                throw new CdpException("the browser ended as soon as it started");
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Asks the browser to leave by itself, which also takes a process its launcher handed over to.</summary>
    private static async Task CloseAsync(CdpClient cdp, Task<ProcessResult> process)
    {
        using var limit = new CancellationTokenSource(CloseTime);
        try
        {
            await cdp.SendAsync("Browser.close", ct: limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is CdpException or OperationCanceledException or IOException or InvalidOperationException)
        {
            // It may close the connection before answering.
        }

        try
        {
            await process.WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or Win32Exception or IOException or InvalidOperationException)
        {
            // Killed next.
        }

        await cdp.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Kills what is left of the process tree and waits for it to be gone.</summary>
    private static async Task StopAsync(CancellationTokenSource stop, Task<ProcessResult> process)
    {
        await stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await process.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or Win32Exception or IOException or InvalidOperationException)
        {
            // It never started, or is already gone.
        }
    }

    private static async Task DeleteAsync(string folder)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The browser releases its files a moment after it exits.
                await Task.Delay(200).ConfigureAwait(false);
            }
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static bool PortInUse(int port)
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port);
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static IEnumerable<string> Locations()
    {
        if (OperatingSystem.IsWindows())
        {
            var roots = new[]
            {
                Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.LocalApplicationData,
            }.Select(folder => Environment.GetFolderPath(folder)).Where(root => root.Length > 0).ToList();
            return new[] { @"Microsoft\Edge\Application\msedge.exe", @"Google\Chrome\Application\chrome.exe" }
                .SelectMany(program => roots.Select(root => Path.Combine(root, program)));
        }

        if (OperatingSystem.IsMacOS())
            return
            [
                "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge",
                "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
                "/Applications/Chromium.app/Contents/MacOS/Chromium",
            ];

        return
        [
            "/usr/bin/microsoft-edge", "/usr/bin/google-chrome", "/opt/google/chrome/chrome", "/usr/bin/chromium",
            "/usr/bin/chromium-browser", "/snap/bin/chromium",
        ];
    }
}

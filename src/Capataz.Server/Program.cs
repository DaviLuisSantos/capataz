using Capataz.Cli;
using Capataz.Client.I18n;
using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Persistence;
using Capataz.Server;

// A replacement started by "apply" waits for the server it replaces to exit before it opens the port. The old server
// drains its running jobs on shutdown (about 30 s), so the wait is far longer; if it still runs after that, this one
// gives up instead of starting on a busy port.
if (int.TryParse(Environment.GetEnvironmentVariable(ServerRestart.WaitPidVariable), out var waitPid) && waitPid > 0)
{
    // Not passed on to the jobs or to a later restart of this server.
    Environment.SetEnvironmentVariable(ServerRestart.WaitPidVariable, null);
    try
    {
        using var previous = System.Diagnostics.Process.GetProcessById(waitPid);
        if (!previous.WaitForExit(120_000))
        {
            var message = $"{DateTimeOffset.Now:O} [Error] The server being replaced (pid {waitPid}) did not exit within 120 s; this replacement is not starting.";
            Console.Error.WriteLine(message);
            try
            {
                var logFile = Path.Combine(DataPaths.DefaultRoot(), "logs", "server.log");
                Directory.CreateDirectory(Path.GetDirectoryName(logFile)!);
                File.AppendAllText(logFile, message + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The console line above is all that is left.
            }
            return 1;
        }
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
    {
        // Already gone.
    }
}

// Piped output is UTF-8, so `capataz mcp` and scripts get accents intact; an interactive console is left as it is.
if (Console.IsOutputRedirected)
{
    try
    {
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        // No console to set the code page on: the default encoding stays.
    }
}

// --lang <pt|en|auto> picks the interface language of this run. Taken out here, so no command has to know it.
for (var i = 0; i < args.Length && args[i] != "--";)
{
    var inline = args[i].StartsWith("--lang=", StringComparison.Ordinal);
    if (!inline && args[i] != "--lang")
    {
        i++;
        continue;
    }

    var language = inline ? args[i]["--lang=".Length..] : i + 1 < args.Length ? args[i + 1] : "";
    if (language != "auto" && !Texts.Languages.Contains(language))
    {
        Console.Error.WriteLine(Texts.T("common.lang.invalid", ("value", language)));
        return 2;
    }

    Texts.Use(language);
    args = [.. args[..i], .. args[(i + (inline ? 1 : 2))..]];
}

// Any subcommand other than "serve", or a help option, is the command-line client; everything else starts the server.
// No arguments in a real terminal opens the interactive session (`capataz chat`); redirected or hosted runs still serve.
var interactive = args.Length == 0 && !Console.IsInputRedirected && !Console.IsOutputRedirected;
if (interactive || CliArgs.IsClientCommand(args))
{
    var code = await CliApp.RunAsync(args, Console.Out, Console.Error);
    if (code != CliApp.RunServerExitCode)
        return code;
}

// "serve" is not a configuration argument: the command-line provider would swallow the next argument as its value.
var serverArgs = args.Length > 0 && string.Equals(args[0], "serve", StringComparison.OrdinalIgnoreCase) ? args[1..] : args;
var builder = WebApplication.CreateBuilder(serverArgs);

// Layered config ({"Capataz": {...}} each): the versioned base (<repo>/config/base.json, else the embedded copy), then
// this machine's exceptions (<DataDirectory>/config.json), pre-merged so lists replace; environment and command line still win.
var dataDirectory = builder.Configuration[$"{CapatazOptions.Section}:{nameof(CapatazOptions.DataDirectory)}"] ?? DataPaths.DefaultRoot();
// The detected layer sits between them: it switches off what this machine lacks (Ollama down, no key, no executable).
// An empty base (test hosts) has nothing to switch off, so nothing is probed.
IReadOnlyList<string> importedKeys = [];
var capabilities = new MachineCapabilities(true, true, true, null, null, new Dictionary<string, string>(), ClaudeFound: true, CodexFound: true, GeminiKey: true);
var (mergedConfig, configLayers) = LayeredConfig.Build(dataDirectory, (baseLayer, machineLayer) =>
{
    if (baseLayer.Count == 0)
        return new System.Text.Json.Nodes.JsonObject();
    var layers = ConfigLayers.Merge(baseLayer, machineLayer);
    // A key saved after the desktop (or terminal) that starts this server was opened is not in the inherited environment.
    importedKeys = UserEnvironment.ImportApiKeys(layers);
    capabilities = CapabilityProbe.ProbeLocal(layers);
    return DetectedLayer.Build(baseLayer, machineLayer, capabilities);
});
builder.Configuration.AddJsonStream(mergedConfig);
builder.Configuration.AddEnvironmentVariables();
builder.Configuration.AddCommandLine(serverArgs);
builder.Services.AddSingleton(configLayers);
builder.Services.AddSingleton(new StartupSources(
    new ConfigurationBuilder().AddEnvironmentVariables().Build(),
    new ConfigurationBuilder().AddCommandLine(serverArgs).Build()));
builder.Services.AddSingleton(capabilities);
builder.Services.AddSingleton<ConfigState>();
builder.Services.AddSingleton(_ => new OpenRouterAuth(new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, TimeProvider.System));
builder.Services.AddSingleton(sp => new ServerRestart(
    sp.GetRequiredService<Capataz.Core.Jobs.JobRunnerHost>(), sp.GetRequiredService<Capataz.Core.Jobs.JobAdmission>(),
    sp.GetRequiredService<IHostApplicationLifetime>(),
    ServerRestart.LaunchReplacement, serverArgs));

// A server started in the background has no console: it also logs to <DataDirectory>/logs/server.log.
// Registered through a factory so the container disposes it and releases the file.
var serverLog = Path.Combine(dataDirectory, "logs", "server.log");
builder.Logging.Services.AddSingleton<ILoggerProvider>(_ => new FileLoggerProvider(serverLog));

// CAPATAZ_DSH is the fallback `capataz doctor` checks, so the server must honor it too (explicit config wins).
var dshKey = $"{CapatazOptions.Section}:{nameof(CapatazOptions.Dsh)}:{nameof(DshOptions.Executable)}";
if (builder.Configuration[dshKey] is not { Length: > 0 } && Environment.GetEnvironmentVariable("CAPATAZ_DSH") is { Length: > 0 } dshEnv)
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [dshKey] = dshEnv });

// Loopback only, whatever --urls or ASPNETCORE_URLS say, plus Capataz:Remote:Listen when set (remote mode, token required).
var port = builder.Configuration.GetValue($"{CapatazOptions.Section}:{nameof(CapatazOptions.Port)}", new CapatazOptions().Port);
var remoteListen = builder.Configuration[$"{CapatazOptions.Section}:{nameof(CapatazOptions.Remote)}:{nameof(RemoteOptions.Listen)}"];
var endpoints = RemoteAccess.Endpoints(port, remoteListen);
builder.WebHost.ConfigureKestrel(k =>
{
    foreach (var endpoint in endpoints)
        k.Listen(endpoint);
});

builder.Services.AddCapataz(builder.Configuration);
builder.Services.AddCapatazTelemetry(builder.Configuration);
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(o => CapatazJson.Apply(o.SerializerOptions));

var app = builder.Build();

// The hosted services open and migrate the database before Kestrel binds the port, so a second server would touch the
// files of the running one before failing on "address in use". Test hosts bind no port.
var bindsPort = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().GetType().Namespace
    ?.StartsWith("Microsoft.AspNetCore.Server.Kestrel", StringComparison.Ordinal) == true;
if (bindsPort && PortGuard.FirstInUse(endpoints) is { } busy)
{
    Console.Error.WriteLine($"Not starting: {busy} is already in use, probably by another Capataz server.");
    await app.DisposeAsync();
    return 1;
}

if (bindsPort && VirtualizedDataGuard.Redirected(app.Services.GetRequiredService<DataPaths>().DatabasePath) is { } redirected)
{
    Console.Error.WriteLine($"Not starting: this process sees a private copy of the database ({redirected}), not the one in the data "
        + "directory. It was started from inside another app's package: start Capataz from your own terminal.");
    await app.DisposeAsync();
    return 1;
}

// A server that is still starting has not bound the port yet, but it already holds its data directory.
using var dataLock = bindsPort
    ? await DataDirectoryLock.TryAcquireAsync(app.Services.GetRequiredService<DataPaths>().Root, TimeSpan.FromSeconds(10))
    : null;
if (dataLock is null && bindsPort)
{
    Console.Error.WriteLine($"Not starting: another Capataz server is using {app.Services.GetRequiredService<DataPaths>().Root}.");
    await app.DisposeAsync();
    return 1;
}

// The logon task an older install left on %LOCALAPPDATA%\Capataz\bin would bring that binary back at the next logon.
var installDirectory = app.Configuration[$"{CapatazOptions.Section}:Update:InstallDirectory"] is { Length: > 0 } configuredInstall
    ? configuredInstall
    : Capataz.Cli.Updater.DefaultInstallDirectory(OperatingSystem.IsWindows());
_ = Task.Run(() =>
{
    if (Capataz.Cli.Install.StartupTask.Sync(Environment.ProcessPath, installDirectory) is { } oldCommand)
        app.Logger.LogInformation("Scheduled task {Task} now starts {Exe} (was: {Old})",
            Capataz.Cli.Install.StartupTask.TaskName, Environment.ProcessPath, oldCommand);
    foreach (var moved in Capataz.Cli.Install.UserEnvironment.SyncToInstallDir(Environment.ProcessPath, installDirectory))
        app.Logger.LogInformation("{Entry} now points at {Dir}", moved, installDirectory);
});

if (await Capataz.Core.Git.GitVersionCheck.CheckAsync(app.Services.GetRequiredService<Capataz.Core.Git.GitClient>()) is { } oldGit)
    app.Logger.LogError("{Problem}", oldGit);

if (configLayers.BaseSource.Error is { } baseError)
    app.Logger.LogWarning("Base config ({Origin}): {Error}", configLayers.BaseSource.Origin, baseError);

if (importedKeys.Count > 0)
    app.Logger.LogInformation("Read from the user's saved environment variables: {Names}", string.Join(", ", importedKeys));
// What the detected layer switched off: without this a missing worker just never shows up.
foreach (var (name, note) in capabilities.Notes)
    app.Logger.LogWarning("{Name} is off on this machine: {Note}", name, note);
if (Capataz.Cli.Doctor.NoProviderMessage(capabilities) is { } noProvider)
    app.Logger.LogWarning("{Problem}", noProvider);

if (!string.IsNullOrWhiteSpace(remoteListen))
{
    // Created now, so `capataz remote token` has something to print before the first remote request.
    var token = app.Services.GetRequiredService<RemoteToken>();
    token.GetOrCreate();
    app.Logger.LogWarning("Remote mode: also listening on {Listen}; requests not from loopback need the token in {TokenFile}.",
        remoteListen, token.FilePath);
}

if (app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<CapatazOptions>>().Value.Fleet.Receive)
{
    // Created now, so `capataz remote fleet-token` prints the one this server checks.
    var fleetToken = app.Services.GetRequiredService<FleetToken>();
    fleetToken.GetOrCreate();
    app.Logger.LogInformation("Receiving usage data of other installations; they need the token in {TokenFile}.", fleetToken.FilePath);
    if (string.IsNullOrWhiteSpace(remoteListen))
        app.Logger.LogWarning("Fleet:Receive is on, but Remote:Listen is empty: only installations on this machine can send.");
}

app.UseAuditTrail();
app.UseAccessGuard();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.MapUi();
app.MapTaskEndpoints();
app.MapJobEndpoints();
app.MapArtifactEndpoints();
app.MapApprovalEndpoints();
app.MapProjectEndpoints();
app.MapWorkspaceEndpoints();
app.MapMemoryEndpoints();
var freeCalls = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<CapatazOptions>>().Value.FreeCalls;
if (freeCalls.Enabled || freeCalls.CollectTelemetry)
    Capataz.Core.Stats.FreeCallTelemetry.Start(app.Services.GetRequiredService<DataPaths>().Root,
        app.Services.GetRequiredService<TimeProvider>().GetUtcNow());
app.MapStatsEndpoints();
app.MapFleetEndpoints();
app.MapUsageEndpoints();
app.MapAdminEndpoints();
app.MapUpdateEndpoints();
app.MapConfigEndpoints();
app.MapProviderKeyEndpoints();
app.MapRemoteAccessEndpoints();
app.MapA2aEndpoints();
app.MapModelsEndpoints();

app.Run();
return 0;

public partial class Program;

using System.Net;
using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Persistence;
using Capataz.Server;

// Any subcommand other than "serve" is the command-line client; everything else starts the server.
// No arguments in a real terminal opens the interactive session (`capataz chat`); redirected or hosted runs still serve.
var interactive = args.Length == 0 && !Console.IsInputRedirected && !Console.IsOutputRedirected;
if (interactive || (args.Length > 0 && !args[0].StartsWith('-') && !string.Equals(args[0], "serve", StringComparison.OrdinalIgnoreCase)))
{
    var code = await CliApp.RunAsync(args, Console.Out, Console.Error);
    if (code != CliApp.RunServerExitCode)
        return code;
}

// "serve" is not a configuration argument: the command-line provider would swallow the next argument as its value.
var serverArgs = args.Length > 0 && string.Equals(args[0], "serve", StringComparison.OrdinalIgnoreCase) ? args[1..] : args;
var builder = WebApplication.CreateBuilder(serverArgs);

// Optional global config: <DataDirectory>/config.json ({"Capataz": {...}}); environment and command line still win.
var dataDirectory = builder.Configuration[$"{CapatazOptions.Section}:{nameof(CapatazOptions.DataDirectory)}"] ?? DataPaths.DefaultRoot();
var globalConfig = Path.Combine(dataDirectory, "config.json");
if (File.Exists(globalConfig))
{
    builder.Configuration.AddJsonFile(globalConfig, optional: true, reloadOnChange: false);
    builder.Configuration.AddEnvironmentVariables();
    builder.Configuration.AddCommandLine(serverArgs);
}

// A server started in the background has no console: it also logs to <DataDirectory>/logs/server.log.
// Registered through a factory so the container disposes it and releases the file.
var serverLog = Path.Combine(dataDirectory, "logs", "server.log");
builder.Logging.Services.AddSingleton<ILoggerProvider>(_ => new FileLoggerProvider(serverLog));

// CAPATAZ_DSH is the fallback `capataz doctor` checks, so the server must honor it too (explicit config wins).
var dshKey = $"{CapatazOptions.Section}:{nameof(CapatazOptions.Dsh)}:{nameof(DshOptions.Executable)}";
if (builder.Configuration[dshKey] is not { Length: > 0 } && Environment.GetEnvironmentVariable("CAPATAZ_DSH") is { Length: > 0 } dshEnv)
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [dshKey] = dshEnv });

// Loopback only, whatever --urls or ASPNETCORE_URLS say.
var port = builder.Configuration.GetValue($"{CapatazOptions.Section}:{nameof(CapatazOptions.Port)}", new CapatazOptions().Port);
builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));

builder.Services.AddCapataz(builder.Configuration);
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(o => CapatazJson.Apply(o.SerializerOptions));

var app = builder.Build();

app.UseHostGuard();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.MapUi();
app.MapTaskEndpoints();
app.MapJobEndpoints();
app.MapProjectEndpoints();
app.MapStatsEndpoints();
app.MapAdminEndpoints();

app.Run();
return 0;

public partial class Program;

namespace Capataz.Server;

/// <summary>The environment variables and the command line the server started with, each in its own configuration.</summary>
public sealed record StartupSources(IConfiguration Env, IConfiguration Cli);

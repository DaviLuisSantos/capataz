using System.Net;
using Capataz.Core;
using Capataz.Server;

var builder = WebApplication.CreateBuilder(args);

// Loopback only, whatever --urls or ASPNETCORE_URLS say.
var port = builder.Configuration.GetValue($"{CapatazOptions.Section}:{nameof(CapatazOptions.Port)}", new CapatazOptions().Port);
builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, port));

builder.Services.AddCapataz(builder.Configuration);
builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(o => CapatazJson.Apply(o.SerializerOptions));

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();
app.MapTaskEndpoints();
app.MapJobEndpoints();

app.Run();

public partial class Program;

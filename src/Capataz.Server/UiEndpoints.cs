using System.Reflection;

namespace Capataz.Server;

public static class UiEndpoints
{
    private static readonly Assembly Asm = typeof(UiEndpoints).Assembly;

    public static IEndpointRouteBuilder MapUi(this IEndpointRouteBuilder app)
    {
        app.MapGet("/", () => Serve("index.html", "text/html; charset=utf-8"));
        app.MapGet("/app.js", () => Serve("app.js", "text/javascript; charset=utf-8"));
        app.MapGet("/app.css", () => Serve("app.css", "text/css; charset=utf-8"));
        // The stylesheet points at its fonts by root-relative url, e.g. /inter-latin-400-normal.woff2.
        app.MapGet("/{name}.woff2", (string name) => Serve(name + ".woff2", "font/woff2"));
        app.MapGet("/{name}.woff", (string name) => Serve(name + ".woff", "font/woff"));
        return app;
    }

    private static IResult Serve(string file, string contentType)
    {
        // Embedded names look like "wwwroot.index.html" (root namespace + folder + file).
        var name = Asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("wwwroot." + file, StringComparison.OrdinalIgnoreCase));
        if (name is null || Asm.GetManifestResourceStream(name) is not { } stream)
            return Results.NotFound();
        return Results.Stream(stream, contentType);
    }
}

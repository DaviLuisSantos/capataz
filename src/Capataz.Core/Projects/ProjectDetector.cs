using System.Text.Json;

namespace Capataz.Core.Projects;

/// <summary>Build and test commands deduced from the files at a project's root; either may be null.</summary>
public sealed record DetectedCommands(string Kind, string? BuildCommand, string? TestCommand);

/// <summary>
/// Deduces build and test commands from the project's root folder. The first recognised kind wins, in this order:
/// .NET, Node, Python, Rust, Go. Returns null when nothing is recognised.
/// </summary>
public static class ProjectDetector
{
    /// <summary>What <c>npm init</c> writes as the test script; it is not a real test command.</summary>
    private const string NpmDefaultTest = "no test specified";

    public static DetectedCommands? Detect(string root)
    {
        if (!Directory.Exists(root))
            return null;
        return DotNet(root) ?? Node(root) ?? Python(root) ?? Rust(root) ?? Go(root);
    }

    private static DetectedCommands? DotNet(string root)
    {
        var solutions = Files(root, "*.sln").Concat(Files(root, "*.slnx")).ToList();
        if (solutions.Count > 1)
        {
            // `dotnet build` refuses a folder with several solutions; name the first one.
            var target = Quote(Path.GetFileName(solutions.Order(StringComparer.OrdinalIgnoreCase).First()));
            return new DetectedCommands("dotnet", $"dotnet build {target}", $"dotnet test {target}");
        }
        if (solutions.Count == 1 || Files(root, "*.csproj").Any())
            return new DetectedCommands("dotnet", "dotnet build", "dotnet test");
        return null;
    }

    private static DetectedCommands? Node(string root)
    {
        var path = Path.Combine(root, "package.json");
        if (!File.Exists(path))
            return null;
        string? build = null, test = null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("scripts", out var scripts)
                && scripts.ValueKind == JsonValueKind.Object)
            {
                if (HasScript(scripts, "build"))
                    build = "npm run build";
                if (HasScript(scripts, "test")
                    && !scripts.GetProperty("test").GetString()!.Contains(NpmDefaultTest, StringComparison.OrdinalIgnoreCase))
                    test = "npm test";
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // A broken package.json is still a Node project; just no commands.
        }
        return new DetectedCommands("node", build, test);
    }

    private static bool HasScript(JsonElement scripts, string name) =>
        scripts.TryGetProperty(name, out var s) && s.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(s.GetString());

    private static DetectedCommands? Python(string root) =>
        File.Exists(Path.Combine(root, "pyproject.toml"))
        || File.Exists(Path.Combine(root, "pytest.ini"))
        || Directory.Exists(Path.Combine(root, "tests"))
            ? new DetectedCommands("python", null, "pytest")
            : null;

    private static DetectedCommands? Rust(string root) =>
        File.Exists(Path.Combine(root, "Cargo.toml")) ? new DetectedCommands("rust", "cargo build", "cargo test") : null;

    private static DetectedCommands? Go(string root) =>
        File.Exists(Path.Combine(root, "go.mod")) ? new DetectedCommands("go", "go build ./...", "go test ./...") : null;

    private static IEnumerable<string> Files(string root, string pattern)
    {
        try
        {
            return Directory.EnumerateFiles(root, pattern, SearchOption.TopDirectoryOnly).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string Quote(string name) => name.Contains(' ') ? $"\"{name}\"" : name;
}

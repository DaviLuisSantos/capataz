using System.Text.RegularExpressions;

namespace Capataz.Tests;

/// <summary>The allowed direction between the Core namespaces (docs/architecture.md), read from the sources.</summary>
public class ArchitectureTests
{
    [Theory]
    [InlineData("Contracts", "Jobs", "Events", "Workers", "Budget")]
    [InlineData("Events", "Jobs")]
    [InlineData("Workers", "Jobs", "Budget")]
    [InlineData("Completions", "Jobs", "Events", "Budget")]
    [InlineData("Kinds", "Jobs", "Workers", "Budget")]
    [InlineData("Privacy", "Jobs", "Events", "Workers", "Budget", "Completions")]
    [InlineData("Artifacts", "Jobs", "Workers")]
    [InlineData("Fleet", "Jobs", "Workers", "Budget")]
    [InlineData("Media", "Jobs", "Workers", "Kinds")]
    public void Core_namespace_does_not_depend_on(string from, params string[] forbidden)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Capataz.sln")))
            root = root.Parent;
        var folder = Path.Combine(root!.FullName, "src", "Capataz.Core", from);
        var files = Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories);
        Assert.NotEmpty(files);

        // Both "using Capataz.Core.X" and a qualified "Core.X.Type"; comments (crefs) do not count.
        var reference = new Regex($@"(?:Capataz\.Core|(?<![\w.])Core)\.(?:{string.Join('|', forbidden)})\b");
        var found = files
            .SelectMany(file => File.ReadLines(file)
                .Select(line => Regex.Replace(line, "//.*$", ""))
                .Where(line => reference.IsMatch(line))
                .Select(line => $"{Path.GetFileName(file)}: {line.Trim()}"))
            .ToList();

        Assert.True(found.Count == 0, $"{from} must not depend on {string.Join(", ", forbidden)}:\n{string.Join('\n', found)}");
    }
}

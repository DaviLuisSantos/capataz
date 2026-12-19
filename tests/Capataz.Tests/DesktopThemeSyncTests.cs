// Needs DesktopTheme.cs linked into this project and DESKTOP_THEME_TESTS defined (see Capataz.Tests.csproj).
#if DESKTOP_THEME_TESTS
using System.Text.RegularExpressions;
using Capataz.Desktop;

namespace Capataz.Tests;

/// <summary>The desktop presets must keep the colors of the Web UI presets in theme.ts.</summary>
public sealed class DesktopThemeSyncTests
{
    private const string Hex = "'(#[0-9a-fA-F]{6})'";

    [Fact]
    public void DesktopPresetsMatchTheWebPresets()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Capataz.Web", "src", "theme.ts"));

        // The colors below are read by position.
        Assert.Contains("(fundo: string, texto: string, vez: string, rodando: string,", source);

        var presets = Regex.Matches(
            source,
            $@"id:\s*'([\w-]+)',\s*label:\s*'[^']*',\s*colors:\s*colors\(\s*{Hex},\s*{Hex},\s*{Hex},\s*{Hex}");
        Assert.Equal(new[] { "prumo", "cal", "planta", "slate", "dracula" }, presets.Select(m => m.Groups[1].Value));

        foreach (Match preset in presets)
        {
            var id = preset.Groups[1].Value;
            var desktop = DesktopTheme.For(id);

            Assert.Equal(id, desktop.Name);
            Assert.Equal(
                (id, DesktopTheme.ParseColor(preset.Groups[2].Value)!.Value, DesktopTheme.ParseColor(preset.Groups[3].Value)!.Value,
                    DesktopTheme.ParseColor(preset.Groups[5].Value)!.Value),
                (id, desktop.Background, desktop.Foreground, desktop.Accent));
        }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Capataz.sln")))
            dir = dir.Parent;
        Assert.True(dir is not null, "Capataz.sln not found above the test directory.");
        return dir!.FullName;
    }
}
#endif

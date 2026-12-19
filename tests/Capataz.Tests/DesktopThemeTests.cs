// Needs DesktopTheme.cs linked into this project and DESKTOP_THEME_TESTS defined (see Capataz.Tests.csproj):
// the Desktop project targets net10.0-windows and cannot be referenced from here.
#if DESKTOP_THEME_TESTS
using System.Text.Json;
using Capataz.Desktop;

namespace Capataz.Tests;

/// <summary>How the desktop app reads the Web UI's theme message.</summary>
public sealed class DesktopThemeTests
{
    private static DesktopTheme Read(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return DesktopTheme.FromMessage(doc.RootElement);
    }

    [Theory]
    [InlineData("#000000", 0x000000)]
    [InlineData("#ff0000", 0x0000ff)]
    [InlineData("#00FF00", 0x00ff00)]
    [InlineData("#0000ff", 0xff0000)]
    [InlineData("#123456", 0x563412)]
    public void ConvertsToColorRef(string text, int expected) =>
        Assert.Equal(expected, DesktopTheme.ToColorRef(DesktopTheme.ParseColor(text)!.Value));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("#fff")]
    [InlineData("123456")]
    [InlineData("#12345g")]
    [InlineData("# 12345")]
    [InlineData("#1234567")]
    [InlineData("rgb(1,2,3)")]
    public void RejectsAnInvalidColor(string? text) => Assert.Null(DesktopTheme.ParseColor(text));

    [Theory]
    [InlineData(null, "prumo")]
    [InlineData("meu", "prumo")]
    [InlineData("nope", "prumo")]
    [InlineData("prumo", "prumo")]
    [InlineData("cal", "cal")]
    [InlineData("light", "cal")]
    [InlineData("planta", "planta")]
    [InlineData("slate", "slate")]
    [InlineData("dracula", "dracula")]
    public void ResolvesTheName(string? name, string expected) => Assert.Equal(expected, DesktopTheme.For(name).Name);

    [Fact]
    public void UsesTheColorsOfTheMessage()
    {
        var t = Read("""{"type":"theme","value":"meu","background":"#010203","foreground":"#040506","accent":"#070809","caption":"#0a0b0c","dark":false}""");
        Assert.Equal(DesktopTheme.ParseColor("#010203"), t.Background);
        Assert.Equal(DesktopTheme.ParseColor("#040506"), t.Foreground);
        Assert.Equal(DesktopTheme.ParseColor("#070809"), t.Accent);
        Assert.Equal(0x0c0b0a, t.CaptionColor);
        Assert.False(t.Dark);
    }

    [Fact]
    public void AMessageWithOnlyTheNameUsesThePreset() =>
        Assert.Equal(DesktopTheme.For("planta"), Read("""{"type":"theme","value":"planta"}"""));

    [Fact]
    public void AnInvalidFieldFallsBackOnItsOwn()
    {
        var t = Read("""{"value":"dracula","background":"red","foreground":12,"accent":"#070809","caption":null,"dark":"no"}""");
        Assert.Equal(DesktopTheme.For("dracula") with { Accent = DesktopTheme.ParseColor("#070809")!.Value }, t);
    }

    [Fact]
    public void ReadsTheIconColorsAndFallsBackToTheBrandOnes()
    {
        var t = Read("""{"value":"cal","iconGround":"#010203","iconFigure":"#040506"}""");
        Assert.Equal(DesktopTheme.ParseColor("#010203"), t.IconGround);
        Assert.Equal(DesktopTheme.ParseColor("#040506"), t.IconFigure);

        var old = Read("""{"value":"cal","iconGround":"nope"}""");
        Assert.Equal(DesktopTheme.ParseColor("#15181b"), old.IconGround);
        Assert.Equal(DesktopTheme.ParseColor("#f5b83d"), old.IconFigure);
    }
}
#endif

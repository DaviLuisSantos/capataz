using System.Text.Json;
using System.Text.RegularExpressions;
using Capataz.Cli;
using Capataz.Client.I18n;
using Capataz.Core.Kinds.Engines;

namespace Capataz.Tests;

// The language is process-wide: these tests change it, so they do not run beside the ones that assert English text.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TextsCollection
{
    public const string Name = "Texts";
}

[Collection(TextsCollection.Name)]
public sealed class TextsTests : IDisposable
{
    private static readonly string[] Areas = ["common", "cli-run", "cli-events", "cli-reports", "desktop"];

    private readonly string? _variable = Environment.GetEnvironmentVariable("CAPATAZ_LANG");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CAPATAZ_LANG", _variable);
        Texts.Use("en");
    }

    [Fact]
    public void Replaces_variables_in_the_active_language()
    {
        Texts.Use("pt");
        Assert.Equal("Idioma inválido em --lang: '{n}'. Use pt, en ou auto.", Texts.T("common.lang.invalid", ("value", "{n}")));

        Texts.Use("en");
        Assert.Equal("Invalid language for --lang: 'fr'. Use pt, en or auto.", Texts.T("common.lang.invalid", ("value", "fr")));
    }

    [Theory]
    [InlineData("en", "this machine is missing the Python packages kokoro-onnx and soundfile. Run: pip install kokoro-onnx soundfile")]
    [InlineData("pt", "esta máquina não tem os pacotes Python kokoro-onnx e soundfile. Rode: pip install kokoro-onnx soundfile")]
    public void A_job_with_no_voice_says_what_is_missing_in_the_language_of_the_user(string language, string expected)
    {
        Texts.Use(language);
        var output = new StringWriter();
        var data = JsonSerializer.SerializeToElement(new
        {
            type = "job.failed",
            payload = new { reason = $"subtask A failed: {NarrationVoice.Message(NarrationVoice.Packages)}; completed: []" },
        });

        new LiveRenderer(output, live: true).Render(new SseFrame(null, "job.failed", data));

        Assert.Contains(expected, output.ToString());
    }

    [Fact]
    public void Plural_picks_one_or_other_and_fills_n()
    {
        Assert.Equal("1 job", Texts.Plural("common.units.job", 1));
        Assert.Equal("2 jobs", Texts.Plural("common.units.job", 2));
        Assert.Equal("0 jobs", Texts.Plural("common.units.job", 0));
    }

    [Fact]
    public void A_missing_key_falls_back_to_english_then_portuguese_then_itself()
    {
        var catalogs = new Dictionary<string, Dictionary<string, string>>
        {
            ["es"] = new(),
            ["en"] = new() { ["both"] = "english" },
            ["pt"] = new() { ["both"] = "português", ["only"] = "só em português" },
        };

        Assert.Equal("english", Texts.Lookup(catalogs, "es", "both"));
        Assert.Equal("só em português", Texts.Lookup(catalogs, "es", "only"));
        Assert.Equal("none", Texts.Lookup(catalogs, "es", "none"));
    }

    [Theory]
    [InlineData("pt", "pt")]
    [InlineData("pt_BR.UTF-8", "pt")]
    [InlineData("EN-us", "en")]
    public void Detect_follows_CAPATAZ_LANG(string variable, string expected)
    {
        Environment.SetEnvironmentVariable("CAPATAZ_LANG", variable);

        Assert.Equal(expected, Texts.Detect());
        Texts.Use("auto");
        Assert.Equal(expected, Texts.Language);
    }

    [Fact]
    public void A_merge_says_in_the_active_language_what_was_renamed()
    {
        Texts.Use("pt");

        var text = MergeNotice.Translate("Merged capataz/job-1 into main. What was there was kept as out/a.anterior.md. These could not get their name back: b.anterior.md (in use).");

        Assert.Contains("foi mantido como out/a.anterior.md. ", text);
        Assert.Contains("nome original: b.anterior.md (in use).", text);
        Assert.DoesNotContain("What was there", text);
        Assert.Equal("Nothing to see.", MergeNotice.Translate("Nothing to see."));
    }

    [Fact]
    public void Every_language_has_the_same_keys_and_variables()
    {
        foreach (var area in Areas)
        {
            var english = Read(area, "en");
            foreach (var language in Texts.Languages)
            {
                var other = Read(area, language);
                Assert.Equal(english.Keys.Order(StringComparer.Ordinal), other.Keys.Order(StringComparer.Ordinal));
                foreach (var (key, text) in english)
                    Assert.True(Variables(text).SetEquals(Variables(other[key])), $"{area}.{language}: variables of '{key}' differ.");
            }
        }
    }

    private static Dictionary<string, string> Read(string area, string language)
    {
        var resource = $"Capataz.Client.I18n.{area}.{language}.json";
        using var stream = typeof(Texts).Assembly.GetManifestResourceStream(resource);
        Assert.True(stream is not null, $"{resource} is not embedded.");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream!)!;
    }

    private static HashSet<string> Variables(string text) =>
        Regex.Matches(text, @"\{[A-Za-z][A-Za-z0-9_]*\}").Select(m => m.Value).ToHashSet();
}

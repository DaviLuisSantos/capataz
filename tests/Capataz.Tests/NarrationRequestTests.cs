using Capataz.Cli;
using Capataz.Client.I18n;
using Capataz.Core.Contracts;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Kinds.Engines;
using Capataz.Core.Processes;

namespace Capataz.Tests;

public sealed class NarrationRequestTests
{
    [Theory]
    [InlineData("Quero um vídeo narrado em português. O que é falado aparece na tela junto com a voz, em textos curtos, não a narração inteira.")]
    [InlineData("Um vídeo com narração feminina sobre a feira")]
    [InlineData("Vídeo sobre a feira com locução em off, sem música")]
    [InlineData("Sem música, só a narração")]
    [InlineData("Sem música e com narração calma")]
    [InlineData("Coloque no vídeo uma narração curta")]
    [InlineData("O vídeo precisa de voz e legendas")]
    [InlineData("Não só narrado: também com legendas")]
    [InlineData("A 20 second narrated explainer about compost")]
    [InlineData("Explain compost with a calm voiceover and no music")]
    [InlineData("A short video with a voice reading the text")]
    public void A_voice_that_is_asked_for_counts(string prompt)
    {
        Assert.True(NarrationRequest.Asked("motion", prompt));
        Assert.False(NarrationRequest.Asked("code", prompt));
        Assert.False(NarrationRequest.NeedsVoiceSteps(null, prompt));
    }

    [Theory]
    [InlineData("Um vídeo de 8 segundos. Sem áudio.")]
    [InlineData("Um vídeo sem narração")]
    [InlineData("Não precisa de voz, só música")]
    [InlineData("Sem música nem voz")]
    [InlineData("Com trilha animada, sem locução nem narração")]
    [InlineData("Narração: não")]
    [InlineData("A narração não é necessária")]
    [InlineData("Um vídeo mudo com o título \"Voz do povo\"")]
    [InlineData("Um vídeo sobre como gravar uma narração, sem som")]
    [InlineData("A video with music only, no voiceover")]
    [InlineData("A silent film about compost")]
    [InlineData("Don't add any narration")]
    [InlineData("It does not need a voice")]
    [InlineData("A non-narrated teaser")]
    [InlineData("A teaser for an app with voice recognition")]
    [InlineData("Use background music instead of narration")]
    public void A_refused_voice_music_and_a_silent_film_do_not_count(string prompt) =>
        Assert.False(NarrationRequest.NeedsVoiceSteps("motion", prompt));

    [Fact]
    public void A_transcription_needs_the_same_steps_but_no_voice()
    {
        Assert.True(NarrationRequest.NeedsVoiceSteps("motion", "Transcreva o áudio e mostre as palavras na tela"));
        Assert.False(NarrationRequest.Asked("motion", "Transcreva o áudio e mostre as palavras na tela"));
        Assert.False(NarrationRequest.NeedsVoiceSteps("motion", "No transcription needed"));
    }

    [Theory]
    [InlineData("narration/script.md", true)]
    [InlineData("./narration/script.md", true)]
    [InlineData("narration/**", false)]
    [InlineData("DESIGN.md", false)]
    public void Only_a_contract_with_the_script_makes_a_voice(string file, bool speaks) =>
        Assert.Equal(speaks, ContractPreparer.Speaks(new Subtask("A", "Contract", "Write it", [file], [], "done", "fake")));

    [Theory]
    [InlineData(0, null)]
    [InlineData(3, "the Python packages kokoro-onnx and soundfile")]
    [InlineData(9009, "Python 3 with the packages kokoro-onnx and soundfile")]
    public async Task The_missing_voice_is_named(int exit, string? missing) =>
        Assert.Equal(missing, await NarrationVoice.MissingAsync(new Python(exit), ".", CancellationToken.None));

    private sealed class Python(int exit) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan timeout, CancellationToken ct) =>
            Task.FromResult(new CommandResult(exit, false, false, TimeSpan.Zero, "", ""));
    }
}

[Collection(TextsCollection.Name)]
public sealed class NarrationReasonTests : IDisposable
{
    public void Dispose() => Texts.Use("en");

    [Theory]
    [InlineData("en", "this machine is missing the Python packages kokoro-onnx and soundfile")]
    [InlineData("pt", "esta máquina não tem os pacotes Python kokoro-onnx e soundfile")]
    public void The_detail_of_a_job_says_the_missing_voice_in_the_language_of_the_user(string language, string expected)
    {
        Texts.Use(language);
        var output = new StringWriter();
        var job = FakeCapatazHandler.Job("job-1", JobStatus.Failed) with { Reason = NarrationVoice.Message(NarrationVoice.Packages) };

        Reports.WriteJobDetail(output, job);

        Assert.Contains(expected, output.ToString());
    }
}

using System.Text.RegularExpressions;
using Capataz.Core.Contracts;

namespace Capataz.Core.Kinds;

/// <summary>Whether a video is asked for with a voice, in Portuguese or English. A mention the request refuses does not count.</summary>
public static partial class NarrationRequest
{
    /// <summary>Whether somebody speaks in the video.</summary>
    public static bool Asked(string? kind, string? prompt) => JobKinds.Normalize(kind) == JobKinds.Motion && Mentions(prompt, Voice());

    /// <summary>Whether the video needs the steps between the contract and the scenes, which speak the script and transcribe it.</summary>
    public static bool NeedsVoiceSteps(string? kind, string? prompt) =>
        Asked(kind, prompt) || (JobKinds.Normalize(kind) == JobKinds.Motion && Mentions(prompt, Transcription()));

    private static bool Mentions(string? prompt, Regex term)
    {
        // What is between quotes is a text to show.
        var text = NotOnly().Replace(Quoted().Replace(AccentFolding.Fold(prompt ?? "").ToLowerInvariant(), " "), " ");
        return ClauseEnd().Split(text).Any(clause => term.Matches(clause).Any(m =>
            !Refused().IsMatch(clause[..m.Index]) && !RefusedAfter().IsMatch(clause[(m.Index + m.Length)..]) && !Topic().IsMatch(clause[..m.Index])));
    }

    // All of them read lower-case text without accents. "Voz" and "voice" alone may be what the video is about.
    [GeneratedRegex(@"\b(?:narrad[ao]s?|narracao|narracoes|narr(?:ar|e|ando)|narrat(?:ed?|es|ing|ion|ions)|voice[- ]?overs?|voz(?:es)? (?:em )?off|locuc(?:ao|oes)|text[- ]to[- ]speech|tts|"
        + @"voz (?:feminina|masculina|humana|sintetica|natural|calma|narrando|explicando|falando|lendo)|(?:female|male|human|natural|calm) voice|"
        + @"(?<=\b(?:com|por|precisa de|quero|tem que ter|coloque|adicione|inclua|use|e|nem|sem|with|by|add|use|include|needs?|want|and|or|no|without) (?:um|uma|a|an|the)? ?)(?:voz|voice(?! (?:assistant|recognition|command|control|message|chat|note))|narrador[ae]?|narrator))\b")]
    private static partial Regex Voice();

    [GeneratedRegex(@"\b(?:transcri(?:cao|coes|ca|cas|to|ta|be|bed|bing|ption|ptions)|transcrev\w+)\b")]
    private static partial Regex Transcription();

    // The refusal reaches up to six words, and a word that turns the sentence ends it.
    [GeneratedRegex(@"\b(?:sem|nao|nem|nenhum[a]?|dispens\w+|evit\w+|tir(?:e|a|ar)|remov\w+|em vez d[aeo]|ao inves d[aeo]|without|no(?=[\s-]*$| (?:music|sound|audio|spoken|human|need)\b)|not|non|never|don'?t|doesn'?t|isn'?t|won'?t|avoid|skip|remove|drop|instead of)\b"
        + @"(?:[\s-]+(?!(?:com|mas|so|apenas|somente|porem|with|but|only|just)\b)[\w']+){0,6}[\s-]*$")]
    private static partial Regex Refused();

    [GeneratedRegex(@"^\s*(?::\s*(?:nao|no|none|nenhuma?|off)\b|(?:em \w+ )?(?:nao|not|isn'?t|is not|desligad[ao]|dispensavel|e opcional|is optional|off)\b)")]
    private static partial Regex RefusedAfter();

    [GeneratedRegex(@"\b(?:sobre|acerca de|about)\s+(?:(?:o|a|os|as|um|uma|the|an|how|to|como|fazer|gravar|make|record|que|e|what|is)\s+)*$")]
    private static partial Regex Topic();

    [GeneratedRegex(@"\b(?:nao (?:so|apenas|somente)|not (?:only|just))\b")]
    private static partial Regex NotOnly();

    [GeneratedRegex("""["“”«»][^"“”«»\n]*["“”«»]""")]
    private static partial Regex Quoted();

    [GeneratedRegex(@"[.;,!?()\n]+")]
    private static partial Regex ClauseEnd();
}

using System.Text.RegularExpressions;

namespace Capataz.Core.Jobs;

/// <summary>
/// Recognises a prompt that plainly orders a change ("crie o arquivo X", "fix the bug"). A router answers "question" when
/// in doubt, and a question runs read-only: such an order would end as completed with nothing done.
/// </summary>
public static partial class ChangeOrder
{
    // All matched against lower-case text without accents.
    // The order must open the prompt: later on ("analise e veja o que corrigir") it may only be the subject of a question.
    [GeneratedRegex(@"^\W*(?:(?:por favor|pfv?|please)\W+)?(?:"
        + @"cri(?:e|ar|a)|adicion(?:e|ar|a)|acrescent(?:e|ar|a)|implement(?:e|ar|a)?|corrija|corrig(?:ir|e)|consert(?:e|ar|a)|"
        + @"arrum(?:e|ar|a)|remov(?:a|er|e)|apag(?:ue|ar|a)|exclu(?:a|ir|i)|renome(?:ie|ar|ia)|atualiz(?:e|ar|a)|alter(?:e|ar|a)|"
        + @"mud(?:e|ar|a)|tro(?:que|car|ca)|substitu(?:a|ir|i)|refator(?:e|ar|a)|migr(?:e|ar|a)|"
        + @"create|add|fix|remove|delete|rename|update(?! (?:me|us)\b)|change|replace|refactor|migrate)\b(?!-)")]
    private static partial Regex Opening();

    // "Crie um plano", "create a summary": the result may be the answer itself.
    [GeneratedRegex(@"^\W*(?:\w+\W+){1,6}?(?:planos?|resumos?|listas?|listagem|relatorios?|analises?|explicac(?:ao|oes)|propostas?|"
        + @"ideias?|sugest(?:ao|oes)|comparac(?:ao|oes)|plans?|summar(?:y|ies)|lists?|reports?|analysis|explanations?|proposals?|"
        + @"ideas?|suggestions?|comparisons?)\b")]
    private static partial Regex TextResult();

    [GeneratedRegex(@"\b(?:arquivos?|files?)\b|[\w-]\.[a-z][a-z0-9]{0,5}\b")]
    private static partial Regex NamesFile();

    [GeneratedRegex(@"\b(?:sem|nao|without|do not|don't)\s+(?:alter|mud|modific|mex|chang|modify|touch|edit)\w*\s+(?:em\s+|any\s+|the\s+|o\s+|os\s+)?"
        + @"(?:nada|arquivos?|codigo|anything|files?|code)\b|\b(?:read[- ]only|(?:so|somente|apenas) leitura)\b")]
    private static partial Regex ReadOnly();

    // Not part of ReadOnly, which also decides on the orders of a code job.
    [GeneratedRegex(@"\b(?:sem|nao|without|do not|don't)\s+(?:alter|mud|modific|mex|chang|modify|touch|edit)\w*\s+(?:em\s+)?(?:nenhum|qualquer)\s+(?:arquivo|codigo|coisa)\b")]
    private static partial Regex NoneOfThem();

    // "Pode escrever um relatório?" is an order, whatever its mark.
    [GeneratedRegex(@"^\W*(?:(?:por favor|pfv?|please)\W+)?(?:(?:voce|vc)\s+)?(?:pode|poderia|consegue|can|could|would|will you)\b")]
    private static partial Regex Asking();

    // A dot inside a name or a number ends nothing.
    [GeneratedRegex(@"(?<=[.!?])\s+|\n")]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@"\?\W*$")]
    private static partial Regex QuestionMark();

    /// <summary>
    /// Whether the answer may be the text itself: the prompt says that nothing is to change, or only asks, every sentence with its
    /// question mark, without opening with a request ("pode", "can you").
    /// </summary>
    public static bool MayBeQuestion(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return false;
        var plain = PlainText.Fold(prompt);
        return ReadOnly().IsMatch(plain) || NoneOfThem().IsMatch(plain)
            || (!Asking().IsMatch(plain)
                && SentenceEnd().Split(plain).Where(s => !string.IsNullOrWhiteSpace(s)).All(s => QuestionMark().IsMatch(s)));
    }

    /// <summary>
    /// True only when there is no doubt: the prompt opens with an order to change, asks nothing, does not forbid changes and
    /// does not ask for a text that could be the answer (unless it names the file to put it in).
    /// </summary>
    public static bool IsClear(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Contains('?'))
            return false;
        var plain = PlainText.Fold(prompt);
        return Opening().IsMatch(plain)
            && !ReadOnly().IsMatch(plain)
            && (!TextResult().IsMatch(plain) || NamesFile().IsMatch(plain));
    }
}

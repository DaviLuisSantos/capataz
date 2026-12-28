using System.Text.RegularExpressions;

namespace Capataz.Core.Jobs;

/// <summary>Tells whether a request asks for tests to be written, which is when their strength is worth checking.</summary>
public static partial class TestRequestDetector
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    // "without tests", "do not write tests": removed before looking for the request.
    [GeneratedRegex(@"\b(sem|without|no)\s+(novos\s+|new\s+|unit\s+)?(testes?|tests?)\b|\b(nao|don'?t|do not|never|sem)\s+((precisa|preciso|need)\s+(de\s+|to\s+)?)?(escrev|cri|adicion|acrescent|inclu|add|writ|creat)\w*[^.;\n]{0,40}?\b(testes?|tests?)\b", Options)]
    private static partial Regex Refused();

    [GeneratedRegex(@"\b(escrev(a|e|er)|cri[ae]r?|adicion[ae]r?|acrescent[ae]r?|inclu[ai]r?|cubra|cubrir|cobrir|add(s|ing)?|writ(e|es|ing)|creat(e|es|ing)|includ(e|es|ing)|cover(s|ing)?)\b[^.;\n]{0,60}?\b(testes?|tests?)\b", Options)]
    private static partial Regex Asked();

    [GeneratedRegex(@"\b(cobertura de testes?|test coverage)\b|\b(com|with)\s+(novos\s+|new\s+|unit\s+)?(testes|tests)\b|^\s*(unit\s+)?(testes?|tests?)\s+(unitarios?\s+)?(para|for)\b", Options)]
    private static partial Regex Named();

    public static bool IsTestRequest(string prompt)
    {
        var text = Refused().Replace(PlainText.Fold(prompt ?? ""), " ");
        return Asked().IsMatch(text) || Named().IsMatch(text);
    }
}

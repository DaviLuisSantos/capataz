namespace Capataz.Core.Jobs;

public static class LocalCommitRequest
{
    public static bool Matches(string prompt) =>
        System.Text.RegularExpressions.Regex.IsMatch(prompt,
            @"^\s*(?:please |por favor,? )?(?:(?:faça|faz) (?:o )?|git )?co[m]{1,2}it[ae]?(?: e push| and push)? (?:de )?" +
            @"(?:tudo(?: que (?:só )?(?:está|tá) (?:só )?(?:no )?local)?|todos os arquivos|todas as alterações|all(?: local)?(?: changes)?|everything|my changes|local changes)[.!]?\s*$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
}

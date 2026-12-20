using Capataz.Core.Memory;

namespace Capataz.Tests;

public class SearchTextTests
{
    [Fact]
    public void Expand_appends_the_parts_of_compound_identifiers()
    {
        Assert.Equal(
            "GetUserById em parse_HTTPServer\nGet User By Id parse HTTP Server",
            SearchText.Expand("GetUserById em parse_HTTPServer"));
        Assert.Equal("nada composto aqui", SearchText.Expand("nada composto aqui"));
    }

    [Fact]
    public void Terms_drop_short_and_common_words_repeats_and_the_repository_name()
    {
        var terms = SearchText.Terms(
            "Corrigir no Capataz a fila para quando the Parser with parser falhar", @"d:\projetos\capataz");

        Assert.Equal(["corrigir", "fila", "parser", "falhar"], terms);
    }

    [Fact]
    public void MatchAny_quotes_every_term_and_is_null_without_terms()
    {
        Assert.Equal("\"a\"\"b\" OR \"OR\" OR \"*\"", SearchText.MatchAny(["a\"b", "OR", "*"]));
        Assert.Null(SearchText.MatchAny([]));
    }
}

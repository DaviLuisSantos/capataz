using Capataz.Core.Contracts;

namespace Capataz.Tests;

/// <summary>The table itself, so the result does not depend on the ICU of the machine.</summary>
public class AccentFoldingTests
{
    [Theory]
    [InlineData("ol\u00E1", "ola")]
    [InlineData("AÇÃO Ñandú", "ACAO Nandu")]
    [InlineData("čeština ő ế", "cestina o e")]
    [InlineData("ola\u0301 ac\u0327a\u0303o", "ola acao")]
    [InlineData("øre ß 日本 a_1", "øre ß 日本 a_1")]
    public void Accents_come_off_composed_or_decomposed_and_the_rest_stays(string text, string plain) =>
        Assert.Equal(plain, AccentFolding.Fold(text));
}

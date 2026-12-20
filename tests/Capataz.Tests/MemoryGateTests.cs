using Capataz.Core.Memory;

namespace Capataz.Tests;

public class MemoryGateTests
{
    private static readonly MemoryCitation[] Cited = [new("src/A.cs", Blob: "b1")];

    [Theory]
    [InlineData("falha no_changes", MemoryGate.Operational)]
    [InlineData("stuck_loop: repeated tool Edit", MemoryGate.Operational)]
    [InlineData("corrigido por opencode", MemoryGate.Operational)]
    [InlineData("Não manipular lógica de backend (Core e Server); focar exclusivamente no CLI", MemoryGate.RequestScope)]
    [InlineData("o teste lê a variável api_token=abc123 do ambiente", MemoryGate.Secret)]
    [InlineData("o Parser aceita somente UTF-8", null)]
    public void Reject_says_why_a_lesson_stays_out(string text, string? reason) =>
        Assert.Equal(reason, MemoryGate.Reject(text, Cited, "corrigir o Parser"));

    [Fact]
    public void Reject_asks_for_a_cited_file_and_reads_the_trigger_of_the_repair()
    {
        Assert.Equal(MemoryGate.NoCitation, MemoryGate.Reject("o Parser aceita somente UTF-8", []));
        Assert.Equal(MemoryGate.Operational, MemoryGate.Reject("validar o nulo antes", Cited, trigger: "no_changes"));
        Assert.Null(MemoryGate.Reject("validar o nulo antes", Cited, trigger: "test_failed"));
    }

    [Fact]
    public void Check_tells_a_missing_file_from_a_changed_one()
    {
        var blobs = new Dictionary<string, string> { ["src/A.cs"] = "b2" };

        Assert.Equal(CitationState.Same, MemoryCitations.Check([new("src/A.cs", Blob: "b2")], blobs));
        Assert.Equal(CitationState.Changed, MemoryCitations.Check(Cited, blobs));
        Assert.Equal(CitationState.Missing, MemoryCitations.Check([.. Cited, new("src/B.cs")], blobs));
    }
}

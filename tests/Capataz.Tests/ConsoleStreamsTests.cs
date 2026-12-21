using System.Text;
using Capataz.Cli;

namespace Capataz.Tests;

public class ConsoleStreamsTests
{
    [Fact]
    public void Utf8_reader_keeps_accented_text()
    {
        const string text = "Só não é ação";
        using var stdin = new MemoryStream(Encoding.UTF8.GetBytes(text));

        using var reader = ConsoleStreams.Utf8Reader(stdin);

        Assert.Equal(text, reader.ReadToEnd());
    }
}

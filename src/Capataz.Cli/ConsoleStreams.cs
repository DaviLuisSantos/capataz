using System.Text;

namespace Capataz.Cli;

/// <summary>Standard input as UTF-8 when piped: the console's code page would corrupt accented text (MCP clients send UTF-8).</summary>
public static class ConsoleStreams
{
    public static TextReader Utf8Reader(Stream stdin) => new StreamReader(stdin, new UTF8Encoding(false));

    /// <summary>A typed (not redirected) console keeps its own reader.</summary>
    public static TextReader Input() => Console.IsInputRedirected ? Utf8Reader(Console.OpenStandardInput()) : Console.In;
}

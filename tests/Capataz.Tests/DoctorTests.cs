using Capataz.Cli;
using Xunit;

namespace Capataz.Tests;

public class DoctorTests
{
    [Fact]
    public void DescribeLayers_PrintsBaseAndExceptionCount()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var configPath = Path.Combine(dir, "config.json");
            File.WriteAllText(configPath, "{\"Capataz\":{\"Router\":{\"Model\":\"x\"},\"Name\":\"y\"}}");
            var writer = new StringWriter();

            Doctor.DescribeLayers(writer, configPath, buildRepoRoot: null);

            var text = writer.ToString();
            Assert.Contains("base:", text);
            Assert.Contains("(embedded)", text);
            Assert.Contains("exceções: 2 chaves em config.json", text);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

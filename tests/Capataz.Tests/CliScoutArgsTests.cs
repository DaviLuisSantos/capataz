using Capataz.Cli;

namespace Capataz.Tests;

public class CliScoutArgsTests
{
    [Fact]
    public void Scout_flag_parses_for_run()
    {
        var args = CliArgs.Parse(["run", "--scout", "fix it"]);

        Assert.Null(args.Error);
        Assert.True(args.Has("scout"));
        Assert.False(args.Has("no-scout"));
        Assert.Equal("fix it", args.PositionalText);
    }

    [Fact]
    public void No_scout_flag_parses_for_run()
    {
        var args = CliArgs.Parse(["run", "--no-scout", "fix it"]);

        Assert.Null(args.Error);
        Assert.True(args.Has("no-scout"));
    }

    [Fact]
    public void Scout_takes_no_value()
    {
        Assert.NotNull(CliArgs.Parse(["run", "--scout=1", "x"]).Error);
    }

    [Fact]
    public void Scout_does_not_apply_to_other_commands()
    {
        Assert.NotNull(CliArgs.Parse(["list", "--scout"]).Error);
    }

    [Fact]
    public void Usage_documents_both_flags()
    {
        Assert.Contains("--scout", CliArgs.Usage);
        Assert.Contains("--no-scout", CliArgs.Usage);
    }
}

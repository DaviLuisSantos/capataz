using Capataz.Core.Budget;

namespace Capataz.Tests;

public class AntigravityUsageTests
{
    private const string Reply = """
        {"status":"SUCCESS","num_turns":0,"command":{"name":"usage","data":{"groups":[
          {"name":"Gemini Models","buckets":[
            {"window":"weekly","remaining_fraction":0.75,"reset_time":"2026-12-13T17:43:19Z"},
            {"window":"5h","remaining_fraction":1,"reset_time":"1970-01-01T00:00:00Z"}]},
          {"name":"Claude and GPT models","buckets":[
            {"window":"weekly","remaining_fraction":0.1,"reset_time":"2026-12-08T13:44:45Z"},
            {"window":"monthly","remaining_fraction":0.5},
            {"window":"5h"}]}]}}}
        """;

    [Fact]
    public void Reads_the_used_percent_of_each_group_and_window()
    {
        var (windows, error, billed) = AntigravityUsageReader.Parse(Reply);

        Assert.Null(error);
        Assert.False(billed);
        Assert.Equal(
            [("week", "Gemini", 25), ("session", "Gemini", 0), ("week", "Claude and GPT", 90)],
            windows.Select(w => (w.Kind, w.Scope!, (int)Math.Round(w.UsedPercent))));
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 17, 43, 19, TimeSpan.Zero), windows[0].ResetsAt);
        Assert.Null(windows[1].ResetsAt);
    }

    [Fact]
    public void Skips_disabled_buckets()
    {
        const string json = """
            {"status":"SUCCESS","num_turns":0,"command":{"name":"usage","data":{"groups":[
              {"name":"Claude and GPT models","buckets":[
                {"window":"weekly","remaining_fraction":0,"reset_time":"2026-12-15T18:36:45Z"},
                {"window":"5h","disabled":true,"remaining_fraction":1}]}]}}}
            """;

        var (windows, error, billed) = AntigravityUsageReader.Parse(json);

        Assert.Null(error);
        Assert.False(billed);
        var window = Assert.Single(windows);
        Assert.Equal(("week", "Claude and GPT", 100), (window.Kind, window.Scope!, (int)Math.Round(window.UsedPercent)));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("not json", false)]
    [InlineData("""{"status":"SUCCESS"}""", false)]
    [InlineData("""{"num_turns":1,"response":"hello"}""", true)]
    public void An_unreadable_answer_is_an_error_and_a_billed_one_is_flagged(string output, bool expectedBilled)
    {
        var (windows, error, billed) = AntigravityUsageReader.Parse(output);

        Assert.Empty(windows);
        Assert.NotNull(error);
        Assert.Equal(expectedBilled, billed);
    }

    [Fact]
    public async Task Without_Antigravity_there_are_no_windows_and_no_error()
    {
        var reader = new AntigravityUsageReader(_ => Task.FromResult<string?>(null), TimeProvider.System);

        var status = await reader.GetAsync(CancellationToken.None);

        Assert.Empty(status.Windows);
        Assert.Null(status.Error);
    }
}

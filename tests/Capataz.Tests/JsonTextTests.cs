using Capataz.Core.Completions;

namespace Capataz.Tests;

public sealed class JsonTextTests
{
    [Theory]
    [InlineData("""{"a":1}{"a":2}""", """{"a":2}""")]
    [InlineData("""Here it is: {"a":"}{"} Done.""", """{"a":"}{"}""")]
    [InlineData("""{"a":1} or maybe {"a":2}""", """{"a":1} or maybe {"a":2}""")]
    public void An_answer_written_twice_is_taken_at_its_last_word(string answer, string expected) =>
        Assert.Equal(expected, JsonText.Extract(answer));
}

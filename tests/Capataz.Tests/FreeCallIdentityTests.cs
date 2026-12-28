using Capataz.Core.Budget;

namespace Capataz.Tests;

public class FreeCallIdentityTests
{
    [Fact]
    public void Gemini_separates_models_and_normalizes_case()
    {
        var first = FreeCallIdentity.Key("session", "task", "Gemini", "Gemini-2.5-Pro");
        var same = FreeCallIdentity.Key("session", "task", "gemini", "gemini-2.5-pro");
        var other = FreeCallIdentity.Key("session", "task", "gemini", "gemini-2.5-flash");

        Assert.Equal(first, same);
        Assert.NotEqual(same, other);
    }

    [Fact]
    public void Other_providers_ignore_model_and_normalize_provider_case()
    {
        var without = FreeCallIdentity.Key("session", "task", "OpenRouter", null);
        var withModel = FreeCallIdentity.Key("session", "task", "openrouter", "Some/Model");
        var otherModel = FreeCallIdentity.Key("session", "task", "openrouter", "Another/Model");

        Assert.Equal(without, withModel);
        Assert.Equal(without, otherModel);
    }

    [Fact]
    public void Components_are_delimited_by_json()
    {
        var first = FreeCallIdentity.Key("ab", "c", "gemini", "m");
        var second = FreeCallIdentity.Key("a", "bc", "gemini", "m");
        var third = FreeCallIdentity.Key("a", "b", "cgemini", "m");

        Assert.NotEqual(first, second);
        Assert.NotEqual(second, third);
    }

    [Fact]
    public void Key_is_lowercase_sha256_hex()
    {
        var key = FreeCallIdentity.Key("session", "task", "gemini", null);

        Assert.Equal(64, key.Length);
        Assert.Matches("^[0-9a-f]{64}$", key);
    }
}

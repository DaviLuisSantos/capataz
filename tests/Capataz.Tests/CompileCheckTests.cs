using Capataz.Core.Verification;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>The compile check of a subtask, derived from the job's build or test command.</summary>
public class CompileCheckTests
{
    [Theory]
    [InlineData("dotnet build App.sln", "dotnet test App.sln", "dotnet build App.sln")]
    [InlineData(null, "dotnet test tests/App.Tests", "dotnet build tests/App.Tests")]
    [InlineData(null, "dotnet test App.sln -c Release --no-build --filter \"Name~A B\"", "dotnet build App.sln -c Release")]
    [InlineData(null, "dotnet test --unknown-option", null)]
    [InlineData(null, "dotnet test A && dotnet test B", null)]
    [InlineData(null, "cargo test", "cargo check")]
    [InlineData(null, "cargo test my_test -p core -- --nocapture", "cargo check -p core")]
    [InlineData(null, "pytest", null)]
    [InlineData(null, null, null)]
    public void The_check_command_comes_from_the_build_or_the_test_command(string? build, string? test, string? expected)
    {
        using var repo = new TempDir("capataz-check");
        Assert.Equal(expected, CompileCheck.CommandFor(repo.Path, build, test));
    }

    /// <summary>The verifier restores before a .NET command only when it recognizes it.</summary>
    [Fact]
    public void The_dotnet_check_gets_the_verifiers_restore()
    {
        using var repo = new TempDir("capataz-check");
        var check = CompileCheck.CommandFor(repo.Path, null, "dotnet test tests/App.Tests")!;

        var plan = DotnetVerify.Rewrite(check, sharedRestore: true, artifactsPath: null);

        Assert.Equal(["dotnet restore tests/App.Tests"], plan!.RestoreCommands);
    }

    [Theory]
    [InlineData("""{ "scripts": { "test": "vitest", "typecheck": "tsc --noEmit" } }""", "pnpm run typecheck")]
    [InlineData("""{ "scripts": { "test": "vitest" } }""", null)]
    [InlineData("not json", null)]
    public void A_node_repository_uses_its_typecheck_script(string packageJson, string? expected)
    {
        using var repo = new TempDir("capataz-check");
        File.WriteAllText(Path.Combine(repo.Path, "package.json"), packageJson);

        Assert.Equal(expected, CompileCheck.CommandFor(repo.Path, null, "pnpm test"));
    }
}

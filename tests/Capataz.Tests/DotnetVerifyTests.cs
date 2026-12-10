using Capataz.Core.Verification;

namespace Capataz.Tests;

public class DotnetVerifyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("capataz-dotnet-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string Artifacts => Path.Combine(Path.GetTempPath(), "slot", DotnetVerify.ArtifactsFolder);

    private static string Property => $"\"-p:ArtifactsPath={Path.GetFullPath(Artifacts)}\"";

    [Fact]
    public void BothOff_NoPlan()
    {
        Assert.Null(DotnetVerify.Rewrite("dotnet test", sharedRestore: false, artifactsPath: null));
    }

    [Theory]
    [InlineData("dotnet test", "dotnet test --no-restore", "dotnet restore")]
    [InlineData("dotnet build Capataz.sln", "dotnet build --no-restore Capataz.sln", "dotnet restore Capataz.sln")]
    [InlineData("dotnet test tests/App.Tests --filter FullyQualifiedName~Foo",
        "dotnet test --no-restore tests/App.Tests --filter FullyQualifiedName~Foo", "dotnet restore tests/App.Tests")]
    [InlineData("dotnet test -c Release --filter \"A|B\" App.sln", "dotnet test --no-restore -c Release --filter \"A|B\" App.sln", "dotnet restore App.sln")]
    [InlineData("dotnet test -v:q --nologo -- RunConfiguration.MaxCpuCount=1", "dotnet test --no-restore -v:q --nologo -- RunConfiguration.MaxCpuCount=1", "dotnet restore")]
    public void SharedRestore_RecognizedCommand_GetsNoRestoreAndARestoreFirst(string command, string expected, string restore)
    {
        var plan = DotnetVerify.Rewrite(command, sharedRestore: true, artifactsPath: null);

        Assert.NotNull(plan);
        Assert.Equal(expected, plan.Command);
        Assert.Equal([restore], plan.RestoreCommands);
    }

    [Fact]
    public void Chain_EverySegmentRewritten_OneRestorePerTarget()
    {
        var plan = DotnetVerify.Rewrite("dotnet build App.sln && dotnet test App.sln --no-build", sharedRestore: true, artifactsPath: Artifacts);

        Assert.NotNull(plan);
        Assert.Equal(
            $"dotnet build --no-restore {Property} App.sln && dotnet test --no-restore {Property} App.sln --no-build",
            plan.Command);
        Assert.Equal([$"dotnet restore App.sln {Property}"], plan.RestoreCommands);
    }

    [Fact]
    public void ArtifactsOnly_AddsTheProperty_LeavesTheRestoreToTheBuild()
    {
        var plan = DotnetVerify.Rewrite("dotnet test App.sln", sharedRestore: false, artifactsPath: Artifacts);

        Assert.NotNull(plan);
        Assert.Equal($"dotnet test {Property} App.sln", plan.Command);
        Assert.Empty(plan.RestoreCommands);
    }

    [Theory]
    // Not dotnet build/test.
    [InlineData("npm test")]
    [InlineData("dotnet run --project App")]
    [InlineData("dotnet restore && dotnet test")]
    [InlineData("npm ci && dotnet test")]
    [InlineData("cd src && dotnet test")]
    [InlineData("make test")]
    // Shell syntax beyond &&.
    [InlineData("dotnet test | tee out.txt")]
    [InlineData("dotnet test > out.txt")]
    [InlineData("dotnet build; dotnet test")]
    [InlineData("dotnet build || exit 1")]
    [InlineData("dotnet test $ARGS")]
    [InlineData("dotnet test %ARGS%")]
    [InlineData("dotnet test & echo done")]
    [InlineData("dotnet test \"unterminated")]
    // Options that change what a restore produces, or that already handle it.
    [InlineData("dotnet test --no-restore")]
    [InlineData("dotnet build -r win-x64")]
    [InlineData("dotnet build --runtime linux-x64")]
    [InlineData("dotnet build -p:Configuration=Release")]
    [InlineData("dotnet build /p:TreatWarningsAsErrors=true")]
    [InlineData("dotnet build --property:Foo=1")]
    [InlineData("dotnet build --source https://example.invalid/nuget")]
    [InlineData("dotnet test --settings test.runsettings")]
    [InlineData("dotnet build --artifacts-path out")]
    [InlineData("dotnet build @build.rsp")]
    [InlineData("dotnet build --self-contained")]
    // Unknown options and several positionals are not guessed.
    [InlineData("dotnet test --some-new-option value")]
    [InlineData("dotnet test App.sln Other.sln")]
    [InlineData("dotnet test --filter")]
    public void UnrecognizedCommand_RunsUntouched(string command)
    {
        Assert.Null(DotnetVerify.Rewrite(command, sharedRestore: true, artifactsPath: Artifacts));
    }

    [Fact]
    public void RestoreStamp_SkipsWhileInputsAreTheSame()
    {
        Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Write("App/Program.cs", "class P {}");
        string[] restores = ["dotnet restore"];

        Assert.False(DotnetVerify.IsRestoreUpToDate(_root, restores, artifactsPath: null));
        DotnetVerify.WriteRestoreStamp(_root, restores);
        Assert.True(DotnetVerify.IsRestoreUpToDate(_root, restores, artifactsPath: null));

        // Source files, bin/obj and dot-folders are not restore inputs.
        Write("App/Program.cs", "class Q {}");
        Write("App/obj/x.props", "changed");
        Write(".git/y.props", "changed");
        Assert.True(DotnetVerify.IsRestoreUpToDate(_root, restores, artifactsPath: null));

        // Another restore command is another key.
        Assert.False(DotnetVerify.IsRestoreUpToDate(_root, ["dotnet restore App"], artifactsPath: null));
    }

    [Theory]
    [InlineData("App/App.csproj")]
    [InlineData("Directory.Packages.props")]
    [InlineData("Directory.Build.targets")]
    [InlineData("global.json")]
    [InlineData("NuGet.Config")]
    [InlineData("App/packages.lock.json")]
    public void RestoreStamp_AnyRestoreInputChange_RestoresAgain(string input)
    {
        Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        string[] restores = ["dotnet restore"];
        DotnetVerify.WriteRestoreStamp(_root, restores);

        Write(input, "<!-- changed -->");

        Assert.False(DotnetVerify.IsRestoreUpToDate(_root, restores, artifactsPath: null));
    }

    [Fact]
    public void RestoreStamp_WithArtifacts_NeedsTheRestoreOutput()
    {
        Write("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var artifacts = Path.Combine(_root, DotnetVerify.ArtifactsFolder);
        string[] restores = ["dotnet restore"];
        DotnetVerify.WriteRestoreStamp(_root, restores);

        Assert.False(DotnetVerify.IsRestoreUpToDate(_root, restores, artifacts));
        Directory.CreateDirectory(Path.Combine(artifacts, "obj"));
        Assert.True(DotnetVerify.IsRestoreUpToDate(_root, restores, artifacts));

        DotnetVerify.ClearRestoreStamp(_root);
        Assert.False(DotnetVerify.IsRestoreUpToDate(_root, restores, artifacts));
    }
}

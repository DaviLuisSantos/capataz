using System.IO.Compression;
using Capataz.Cli.Install;

namespace Capataz.Tests;

public class PackageInstallerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "capataz-pi-" + Guid.NewGuid().ToString("N"));
    private static string Exe => OperatingSystem.IsWindows() ? "capataz.exe" : "capataz";

    public PackageInstallerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string MakeZip(string version, params (string Name, string Content)[] files)
    {
        var path = Path.Combine(_root, $"capataz-{version}-win-x64.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in files)
        {
            using var w = new StreamWriter(zip.CreateEntry(name).Open());
            w.Write(content);
        }
        return path;
    }

    [Fact]
    public void Install_then_rollback_restores_files_and_database()
    {
        var install = Path.Combine(_root, "install");
        var data = Path.Combine(_root, "data");
        Directory.CreateDirectory(install);
        Directory.CreateDirectory(Path.Combine(data, "backups"));
        File.WriteAllText(Path.Combine(install, Exe), "v1");
        File.WriteAllText(Path.Combine(data, "capataz.db"), "novo");
        File.WriteAllText(Path.Combine(data, "capataz.db-wal"), "wal");
        File.WriteAllText(Path.Combine(data, "backups", "capataz-before-2.0.0-20260101000000.db"), "antigo");

        var installer = new PackageInstaller(install);
        var result = installer.Install(MakeZip("2.0.0", (Exe, "v2"), ("extra.txt", "x")), "1.0.0", data);

        Assert.Equal(new InstallResult("1.0.0", "2.0.0"), result);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(install, Exe)));
        Assert.Equal("v1", File.ReadAllText(Path.Combine(install, PackageInstaller.PreviousFolder, Exe)));
        Assert.Contains("\"previousVersion\": \"1.0.0\"", File.ReadAllText(Path.Combine(data, "update.json")));

        var back = installer.Rollback(data);

        Assert.Equal(new InstallResult("2.0.0", "1.0.0"), back);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(install, Exe)));
        Assert.False(File.Exists(Path.Combine(install, "extra.txt"))); // only the new version had it
        Assert.Equal("antigo", File.ReadAllText(Path.Combine(data, "capataz.db")));
        Assert.False(File.Exists(Path.Combine(data, "capataz.db-wal")));
    }

    [Fact]
    public void Package_without_executable_leaves_install_untouched()
    {
        var install = Path.Combine(_root, "install");
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(install, Exe), "v1");

        Assert.Throws<InvalidDataException>(() =>
            new PackageInstaller(install).Install(MakeZip("2.0.0", ("outro.txt", "x")), "1.0.0"));

        Assert.Equal("v1", File.ReadAllText(Path.Combine(install, Exe)));
        Assert.Equal([Path.Combine(install, Exe)], Directory.GetFileSystemEntries(install));
    }
}

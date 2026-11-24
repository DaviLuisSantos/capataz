using System.Diagnostics;
using System.Text;

namespace Capataz.Core.Projects;

public enum FolderPickStatus { Picked, Cancelled, Unsupported }

public sealed record FolderPickResult(FolderPickStatus Status, string? Path, string? Message);

/// <summary>Lets the local user choose a folder with a native dialog, when the server has a desktop.</summary>
public interface IFolderPicker
{
    Task<FolderPickResult> PickAsync(string? initialPath, CancellationToken ct);
}

public sealed class UnsupportedFolderPicker : IFolderPicker
{
    public const string UnsupportedMessage = "Este servidor não tem janela para escolher pasta. Digite o caminho.";

    public Task<FolderPickResult> PickAsync(string? initialPath, CancellationToken ct) =>
        Task.FromResult(new FolderPickResult(FolderPickStatus.Unsupported, null, UnsupportedMessage));
}

/// <summary>Opens a FolderBrowserDialog through <c>powershell.exe -STA</c>; Windows only.</summary>
public sealed class WindowsFolderPicker : IFolderPicker
{
    private const string InitialPathVariable = "CAPATAZ_PICK_INITIAL";

    // A hidden top-most owner form brings the dialog to the foreground; the path goes to stdout, nothing when cancelled.
    private const string Script =
        "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; " +
        "Add-Type -AssemblyName System.Windows.Forms; " +
        "$owner = New-Object System.Windows.Forms.Form; " +
        "$owner.TopMost = $true; $owner.ShowInTaskbar = $false; $owner.StartPosition = 'CenterScreen'; " +
        "$owner.Size = New-Object System.Drawing.Size(1, 1); $owner.Show(); $owner.Activate(); " +
        "$dialog = New-Object System.Windows.Forms.FolderBrowserDialog; " +
        "$dialog.Description = 'Escolha a pasta do projeto'; $dialog.ShowNewFolderButton = $false; " +
        "$initial = $env:" + InitialPathVariable + "; " +
        "if ($initial -and (Test-Path -LiteralPath $initial -PathType Container)) { $dialog.SelectedPath = $initial }; " +
        "$result = $dialog.ShowDialog($owner); " +
        "$owner.Close(); " +
        "if ($result -eq [System.Windows.Forms.DialogResult]::OK) { [Console]::Out.Write($dialog.SelectedPath) }";

    public async Task<FolderPickResult> PickAsync(string? initialPath, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows())
            return new FolderPickResult(FolderPickStatus.Unsupported, null, UnsupportedFolderPicker.UnsupportedMessage);

        var psi = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-STA");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(Script);
        psi.Environment[InitialPathVariable] = initialPath ?? "";

        try
        {
            using var process = Process.Start(psi);
            if (process is null)
                return Unsupported();
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            _ = process.StandardError.ReadToEndAsync(ct);
            try
            {
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw;
            }

            if (process.ExitCode != 0)
                return Unsupported();
            var path = (await stdout.ConfigureAwait(false)).Trim();
            return path.Length == 0
                ? new FolderPickResult(FolderPickStatus.Cancelled, null, null)
                : new FolderPickResult(FolderPickStatus.Picked, path, null);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return Unsupported();
        }
    }

    private static FolderPickResult Unsupported() =>
        new(FolderPickStatus.Unsupported, null, UnsupportedFolderPicker.UnsupportedMessage);
}

public static class FolderPickers
{
    public static IFolderPicker Create() =>
        OperatingSystem.IsWindows() ? new WindowsFolderPicker() : new UnsupportedFolderPicker();
}

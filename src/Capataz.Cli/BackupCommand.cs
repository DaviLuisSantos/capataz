using System.Text.Json.Nodes;
using Capataz.Client.I18n;
using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Persistence;

namespace Capataz.Cli;

internal static class BackupCommand
{
    public static async Task<int> RunAsync(CliArgs args, CapatazClient client, TextWriter output, TextWriter error, CancellationToken ct)
    {
        if (args.Positionals is [] && !args.Has("yes"))
        {
            var result = await client.BackupAsync(ct).ConfigureAwait(false);
            output.WriteLine(Texts.T("backup.created", ("file", result.File)));
            Warnings(output, result.OmittedSecrets, result.Skipped);
            return 0;
        }
        if (args.Positionals is ["list"] && !args.Has("yes"))
        {
            var listing = await client.BackupsAsync(ct).ConfigureAwait(false);
            if (listing.Backups.Count == 0) output.WriteLine(Texts.T("backup.none"));
            foreach (var item in listing.Backups) output.WriteLine($"{item.DateUtc:u}  {item.File}");
            if (listing.LastAttempt is { Error: not null } last)
                output.WriteLine(Texts.T("backup.failed", ("date", last.DateUtc.ToString("u")), ("error", last.Error)));
            return 0;
        }
        error.WriteLine(Texts.T("backup.help"));
        return 2;
    }

    public static async Task<int> RestoreAsync(string file, bool yes, string? directory,
        TextReader input, TextWriter output, TextWriter error)
    {
        try
        {
            var root = Path.GetDirectoryName(Path.GetFullPath(Doctor.ConfigPath(directory)))!;
            var service = new DataBackup(root, Settings(root), TimeProvider.System);
            var result = await service.RestoreAsync(file, manifest =>
            {
                output.WriteLine(Texts.T("backup.preview", ("date", manifest.DateUtc.ToString("u")),
                    ("version", manifest.CapatazVersion), ("root", root)));
                Warnings(output, manifest.OmittedSecrets, manifest.Skipped);
                if (yes) return true;
                output.Write(Texts.T("backup.confirm"));
                return input.ReadLine()?.Trim().ToLowerInvariant() is "sim" or "s" or "yes" or "y";
            }).ConfigureAwait(false);
            if (result is null)
            {
                output.WriteLine(Texts.T("backup.cancelled"));
                return 1;
            }
            output.WriteLine(Texts.T("backup.restored", ("file", result.File)));
            return 0;
        }
        catch (InvalidOperationException ex) when (ex.Message == DataDirectoryLock.FileName)
        {
            error.WriteLine(Texts.T("backup.locked"));
            return 1;
        }
        catch (Exception ex)
        {
            error.WriteLine(Texts.T("backup.refused", ("error", ex.GetType().Name)));
            return 1;
        }
    }

    private static void Warnings(TextWriter output, List<string> omitted, List<string> skipped)
    {
        output.WriteLine(Texts.T("backup.tokens"));
        if (omitted.Count > 0)
            output.WriteLine(Texts.T("backup.secrets", ("paths", string.Join(", ", omitted))));
        if (skipped.Count > 0)
            output.WriteLine(Texts.T("backup.skipped", ("paths", string.Join(", ", skipped))));
    }

    public static void Diagnose(TextWriter output, string root, TimeProvider time)
    {
        try
        {
            var settings = Settings(root);
            var service = new DataBackup(root, settings, time);
            if (!settings.Enabled) output.WriteLine(Texts.T("backup.off"));
            if (service.LastAttempt() is { Error: not null } last)
                output.WriteLine(Texts.T("backup.failed", ("date", last.DateUtc.ToString("u")), ("error", last.Error)));
            if (settings.Enabled)
            {
                var latest = service.List().FirstOrDefault();
                if (latest is null) output.WriteLine(Texts.T("backup.none"));
                else if ((time.GetUtcNow() - latest.DateUtc).TotalHours > 2d * Math.Max(1, settings.IntervalHours))
                    output.WriteLine(Texts.T("backup.stale", ("date", latest.DateUtc.ToString("u"))));
            }
        }
        catch (Exception) { output.WriteLine(Texts.T("backup.unavailable")); }
    }

    private static BackupOptions Settings(string root)
    {
        using var merged = LayeredConfig.Build(root, new JsonObject()).Merged;
        var node = JsonNode.Parse(merged, new JsonNodeOptions { PropertyNameCaseInsensitive = true })?["Capataz"]?["Backup"];
        string? Read(string name) => Environment.GetEnvironmentVariable($"Capataz__Backup__{name}")
            ?? Environment.GetEnvironmentVariable($"Capataz:Backup:{name}") ?? node?[name]?.ToString();
        var options = new BackupOptions();
        if (bool.TryParse(Read("Enabled"), out var enabled)) options.Enabled = enabled;
        if (int.TryParse(Read("IntervalHours"), out var hours)) options.IntervalHours = hours;
        options.Directory = Read("Directory") ?? "";
        return options;
    }
}

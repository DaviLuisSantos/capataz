using System.Diagnostics;

namespace Capataz.Core.Persistence;

/// <summary>
/// Held while a server uses a data directory. The port is bound only after the database was opened, so between the two
/// the port check still sees it free. Offline restore takes this same lock.
/// </summary>
public sealed class DataDirectoryLock : IDisposable
{
    public const string FileName = "server.lock";

    private readonly FileStream _file;

    private DataDirectoryLock(FileStream file) => _file = file;

    /// <summary>
    /// Takes the lock, waiting up to <paramref name="wait"/> for a server that is still closing; null when another one keeps
    /// it. The system releases it when the process ends, however it ends.
    /// </summary>
    public static async Task<DataDirectoryLock?> TryAcquireAsync(string directory, TimeSpan wait)
    {
        var path = Path.Combine(directory, FileName);
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                var temporary = wait == TimeSpan.Zero && !File.Exists(path);
                return new DataDirectoryLock(new FileStream(path, temporary ? FileMode.CreateNew : FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None, 1, temporary ? FileOptions.DeleteOnClose : FileOptions.None));
            }
            catch (IOException) when (clock.Elapsed < wait)
            {
                await Task.Delay(100).ConfigureAwait(false);
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    public void Dispose() => _file.Dispose();
}

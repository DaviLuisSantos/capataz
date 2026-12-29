using Capataz.Core.Persistence;

namespace Capataz.Tests;

/// <summary>Two servers starting together: the port is still free, so only the data directory tells the second to give up.</summary>
public class DataDirectoryLockTests
{
    [Fact]
    public async Task A_directory_in_use_is_refused_until_its_server_lets_go()
    {
        var directory = Directory.CreateTempSubdirectory("capataz-lock-").FullName;
        try
        {
            var first = await DataDirectoryLock.TryAcquireAsync(directory, TimeSpan.Zero);
            Assert.NotNull(first);
            Assert.Null(await DataDirectoryLock.TryAcquireAsync(directory, TimeSpan.Zero));

            // One that is closing is waited for.
            var second = DataDirectoryLock.TryAcquireAsync(directory, TimeSpan.FromSeconds(30));
            Assert.False(second.IsCompleted);
            first.Dispose();
            using var taken = await second;
            Assert.NotNull(taken);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

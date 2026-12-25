using System.Diagnostics;

namespace UnitTests;

internal static class FixtureDirectoryCleanup
{
    internal static async Task DeleteAsync(DirectoryInfo directory, TimeSpan? timeout = null)
    {
        TimeSpan budget = timeout ?? TimeSpan.FromSeconds(5);
        Stopwatch elapsed = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                directory.Delete(recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                TimeSpan remaining = budget - elapsed.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    throw;
                }

                // Windows may retain file handles briefly after confirmed process exit.
                await Task.Delay(remaining < TimeSpan.FromMilliseconds(10) ? remaining : TimeSpan.FromMilliseconds(10));
            }
        }
    }
}

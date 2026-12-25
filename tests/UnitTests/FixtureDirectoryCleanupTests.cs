using System.Diagnostics;

namespace UnitTests;

[TestClass]
public sealed class FixtureDirectoryCleanupTests
{
    [TestMethod]
    public async Task ReleasingAWindowsHandleThatDeniesDeletionAllowsCleanupToFinish()
    {
        RequireWindows();
        DirectoryInfo directory = Directory.CreateTempSubdirectory("LLamaServerClient-cleanup-");
        try
        {
            Task cleanup;
            using (FileStream held = new(Path.Combine(directory.FullName, "held"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                cleanup = FixtureDirectoryCleanup.DeleteAsync(directory);
                Assert.IsFalse(cleanup.IsCompleted, "Cleanup must retry while the handle denies deletion.");
            }

            await cleanup.WaitAsync(TimeSpan.FromSeconds(60));
            Assert.IsFalse(Directory.Exists(directory.FullName));
        }
        finally
        {
            await FixtureDirectoryCleanup.DeleteAsync(directory);
        }
    }

    [TestMethod]
    public async Task RetainingAWindowsHandleThatDeniesDeletionReturnsTheFilesystemException()
    {
        RequireWindows();
        DirectoryInfo directory = Directory.CreateTempSubdirectory("LLamaServerClient-cleanup-");
        try
        {
            using FileStream held = new(Path.Combine(directory.FullName, "held"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            TimeSpan budget = TimeSpan.FromMilliseconds(100);
            Stopwatch elapsed = Stopwatch.StartNew();
            Exception error = await Assert.ThrowsAsync<Exception>(() => FixtureDirectoryCleanup.DeleteAsync(directory, budget)
                .WaitAsync(TimeSpan.FromSeconds(60)));
            Assert.IsTrue(error is IOException or UnauthorizedAccessException, $"Expected a filesystem exception, got {error.GetType().Name}.");
            Assert.IsTrue(elapsed.Elapsed >= budget, "Cleanup must retry until its deadline.");
            Assert.IsTrue(Directory.Exists(directory.FullName));
        }
        finally
        {
            await FixtureDirectoryCleanup.DeleteAsync(directory);
        }
    }

    [TestMethod]
    public async Task CleanupOfAnAlreadyRemovedDirectorySucceeds()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("LLamaServerClient-cleanup-");
        directory.Delete();
        await FixtureDirectoryCleanup.DeleteAsync(directory);
        await FixtureDirectoryCleanup.DeleteAsync(directory);
        Assert.IsFalse(Directory.Exists(directory.FullName));
    }

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows file sharing is required to deny deletion with an open handle.");
        }
    }
}

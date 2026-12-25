namespace UnitTests;

public sealed partial class ServerStartupTests
{
    [TestMethod]
    [DoNotParallelize]
    [TestCategory("ServerProcessFixture")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MacOSPublicFactoriesReportUnsupportedOwnershipWithoutHttpAndStopChild(bool router)
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive("This case verifies the macOS owned-startup limitation.");
        }

        await using StartupFixture fixture = new();
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.StartAsync(router).WaitAsync(FixtureWatchdog));

        Assert.AreEqual(
            "Owned server socket verification is supported on Windows and Linux; ownership cannot be established on this platform.",
            error.Message);
        Assert.IsTrue(fixture.Exists("pid"), "The fixture child must have started before ownership verification.");
        Assert.IsFalse(fixture.Exists("requests"), "Unsupported ownership must fail before sending any HTTP request.");
        fixture.AssertStopped();
    }
}

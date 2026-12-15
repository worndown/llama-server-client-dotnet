using LLamaServerClient;

namespace IntegrationTests;

[TestClass]
public sealed class LLamaServerTests : TestBase
{
    [TestMethod]
    public async Task HealthCheck()
    {
        LLamaServer server = new LLamaServer(this.LLamaServerEndpoint, this.LLamaServerApiKey);
        CheckHealthResult result = await server.CheckHealthAsync();
        IReadOnlyList<Model> models = await server.ListModelsAsync();
        Assert.IsTrue(result.Success);
    }
}

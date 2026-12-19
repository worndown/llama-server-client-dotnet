using LLamaServerClient;

namespace IntegrationTests;

[TestClass]
public sealed class LLamaServerTests : TestBase
{
    [TestMethod]
    public async Task ReproTest()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        using LLamaServer server = await LLamaServer.ConnectAsync(
            this.LLamaServerEndpoint, this.LLamaServerApiKey, cancellationToken: timeout.Token);
        CheckHealthResult result = await server.CheckHealthAsync(timeout.Token);
        Assert.IsTrue(result.Success);
        Assert.IsNull(result.Code);
        Assert.IsNull(result.Message);

        Model? model = server.Models.FirstOrDefault(x => x.Id == "meta/Llama-3.2-1B-Instruct");
        Assert.IsNotNull(model);

        await model.LoadAsync(timeout.Token).ConfigureAwait(false);
        Assert.IsTrue(model.Status == ModelStatus.Loaded);
        await model.UnloadAsync(timeout.Token).ConfigureAwait(false);
        Assert.IsTrue(model.Status == ModelStatus.Unloaded);
    }
}

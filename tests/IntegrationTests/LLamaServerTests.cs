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
        await server.InitializeAsync();
        IReadOnlyList<Model> models = server.GetModels();

        Model? model = models.FirstOrDefault(x => x.Id == "meta/Llama-3.2-1B-Instruct");
        Assert.IsNotNull(model);

        await model.LoadAsync().ConfigureAwait(false);
        Assert.IsTrue(model.Status == ModelStatus.Loaded);
        await model.UnloadAsync().ConfigureAwait(false);
        Assert.IsTrue(model.Status == ModelStatus.Unloaded);



        //foreach (Model model in models)
        //{
        //    try
        //    {
        //        await model.LoadAsync();
        //    }
        //    catch (Exception ex)
        //    {
        //        Console.WriteLine(ex.ToString());
        //    }
        //}
    }
}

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

        bool loaded = false;
        while (true)
        {
            Model? model = models.FirstOrDefault(x => x.Id == "meta/Llama-3.2-1B-Instruct");
            if (model is not null)
            {
                try
                {
                    if (!loaded)
                    {
                        await model.LoadAsync();
                        await model.UnloadAsync();
                        loaded = true;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine(ex.ToString());
                }
            }
        }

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

        Assert.IsTrue(result.Success);
    }
}

namespace IntegrationTests;

public abstract class TestBase
{
    protected TestBase()
    {
        string endpoint = Environment.GetEnvironmentVariable("LLAMA_SERVER_ENDPOINT")
                          ?? throw new ApplicationException("LLAMA_SERVER_ENDPOINT is not set.");
        this.LLamaServerEndpoint = new Uri(endpoint);
        this.LLamaServerApiKey = Environment.GetEnvironmentVariable("LLAMA_SERVER_API_KEY");
    }

    protected Uri LLamaServerEndpoint { get; }
    protected string? LLamaServerApiKey { get; }
}

namespace LLamaServerClient;

public class LLamaServerException : Exception
{
    public LLamaServerException()
        : base("Unknown llama-server error.")
    {
    }

    public LLamaServerException(string message)
        : base(message)
    {
    }

    public LLamaServerException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public LLamaServerException(string message, string responseJson)
        : base(message)
    {
        this.RawJsonResponse = responseJson;
    }

    public string? RawJsonResponse { get; }
}

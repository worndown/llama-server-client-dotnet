using System.Net;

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

    public LLamaServerException(ErrorDetails details, string responseJson, HttpStatusCode statusCode)
        : base(details.Message)
    {
        this.Details = details;
        this.RawJsonResponse = responseJson;
        this.StatusCode = statusCode;
    }

    public ErrorDetails? Details { get; }
    public string? RawJsonResponse { get; }
    public HttpStatusCode? StatusCode { get; }
}

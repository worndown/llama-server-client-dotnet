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

    public override string ToString()
    {
        if (string.IsNullOrEmpty(this.RawJsonResponse))
        {
            return base.ToString();
        }

        return $"{this.Message}{Environment.NewLine}JSON: {this.RawJsonResponse}";
    }

    public string? RawJsonResponse { get; }
}

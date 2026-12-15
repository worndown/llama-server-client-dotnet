namespace LLamaServerClient;

public class ErrorDetails
{
    public int Code { get; init; }

    public string Message { get; init; } = string.Empty;

    public string Type { get; init; } = string.Empty;
}

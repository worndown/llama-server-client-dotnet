namespace LLamaServerClient;

public class CheckHealthResult
{
    public bool Success { get; init; }
    public ErrorDetails? Error { get; init; }
}

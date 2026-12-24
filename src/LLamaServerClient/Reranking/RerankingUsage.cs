namespace LLamaServerClient.Reranking;

/// <summary>
/// Contains the server's token usage across all scored query/document pairs.
/// </summary>
/// <remarks>
/// Usage includes pairs omitted by TopN, including requests for zero results.
/// Prompt and total counts are preserved separately without requiring equality.
/// </remarks>
public sealed class RerankingUsage
{
    /// <summary>
    /// Creates usage with the server's prompt and total token counts.
    /// </summary>
    /// <param name="promptTokens">The prompt token count reported by the server.</param>
    /// <param name="totalTokens">The total token count reported by the server.</param>
    internal RerankingUsage(int promptTokens, int totalTokens)
    {
        this.PromptTokens = promptTokens;
        this.TotalTokens = totalTokens;
    }

    /// <summary>
    /// Gets the prompt token count, including pairs omitted from the results.
    /// </summary>
    public int PromptTokens { get; }

    /// <summary>
    /// Gets the total token count reported by the server, including pairs omitted from the results.
    /// </summary>
    public int TotalTokens { get; }
}
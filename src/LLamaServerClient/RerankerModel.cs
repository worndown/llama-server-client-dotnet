namespace LLamaServerClient;

using LLamaServerClient.DTO;

/// <summary>
/// Represents a model classified for document reranking.
/// </summary>
public class RerankerModel : Model
{
    /// <summary>
    /// Initializes a new instance of the RerankerModel class.
    /// </summary>
    /// <param name="id">Model id.</param>
    /// <param name="client">REST client.</param>
    /// <param name="lifetimeToken">Server lifetime cancellation token.</param>
    internal RerankerModel(string id, RestClient client, CancellationToken lifetimeToken = default)
        : base(id, client, lifetimeToken)
    {
    }

    /// <summary>
    /// Sets loaded model properties.
    /// </summary>
    /// <param name="props">Response returned by the /props endpoint.</param>
    internal override void UpdateModelProperties(ModelPropsDto props)
    {
        base.UpdateModelProperties(props);

        // TODO: extract reranking model properties
    }
}


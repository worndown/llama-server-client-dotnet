using LLamaServerClient.DTO;

namespace LLamaServerClient;

/// <summary>
/// Represents a model classified for embedding generation.
/// </summary>
public class EmbeddingModel : Model
{
    /// <summary>
    /// Initializes a new instance of the EmbeddingModel class.
    /// </summary>
    /// <param name="id">Model id.</param>
    /// <param name="client">REST client.</param>
    /// <param name="lifetimeToken">Server lifetime cancellation token.</param>
    internal EmbeddingModel(string id, RestClient client, CancellationToken lifetimeToken = default)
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

        // TODO: extract embedding model properties
    }
}


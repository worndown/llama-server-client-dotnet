using System.Text.Json;
using LLamaServerClient.DTO;

namespace LLamaServerClient;

public class EmbeddingModel : Model
{
    /// <summary>
    /// Initializes a new instance of the EmbeddingModel class.
    /// </summary>
    /// <param name="id">Model id.</param>
    /// <param name="client">REST client.</param>
    internal EmbeddingModel(string id, RestClient client)
        : base(id, client)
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


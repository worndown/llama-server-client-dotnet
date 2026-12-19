namespace LLamaServerClient;

using LLamaServerClient.DTO;

/// <summary>
/// Represents a model classified for chat completion.
/// </summary>
public class ChatCompletionModel : Model
{
    /// <summary>
    /// Initializes a new instance of the ChatCompletionModel class.
    /// </summary>
    /// <param name="id">Model id.</param>
    /// <param name="client">REST client.</param>
    /// <param name="lifetimeToken">Server lifetime cancellation token.</param>
    internal ChatCompletionModel(string id, RestClient client, CancellationToken lifetimeToken = default)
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

        // TODO: extract completion model properties
    }
}

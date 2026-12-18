namespace LLamaServerClient;

using System.Text.Json;
using LLamaServerClient.DTO;

public class ChatCompletionModel : Model
{
    /// <summary>
    /// Initializes a new instance of the ChatCompletionModel class.
    /// </summary>
    /// <param name="id">Model id.</param>
    /// <param name="client">REST client.</param>
    public ChatCompletionModel(string id, RestClient client)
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

        // TODO: extract model properties
    }
}

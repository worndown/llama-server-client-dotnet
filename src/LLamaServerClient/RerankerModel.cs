namespace LLamaServerClient;

using System.Text.Json;

public class RerankerModel : Model
{
    /// <summary>
    /// Initializes a new instance of the RerankerModel class.
    /// </summary>
    /// <param name="id">Model id.</param>
    /// <param name="client">REST client.</param>
    public RerankerModel(string id, RestClient client)
        : base(id, client)
    {
    }

    /// <summary>
    /// Parses loaded model properties.
    /// </summary>
    /// <param name="response">Response returned by the /props endpoint.</param>
    protected override void ParseModelPropsResponse(JsonDocument response)
    {
        base.ParseModelPropsResponse(response);

        // TODO: extract model properties
    }
}


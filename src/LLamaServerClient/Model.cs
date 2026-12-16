using System.Net;
using System.Text.Json;
using LLamaServerClient.DTO;

namespace LLamaServerClient;

[Flags]
public enum Modalities
{
    Unknown = 0,
    Text = 1,
    Image = 2,
    Video = 4,
    Audio = 8
}

/// <summary>
/// Represents LLaMA model.
/// </summary>
public abstract class Model : IEquatable<Model>, IComparable<Model>
{
    /// <summary>
    /// Initializes a new instance of the Model class.
    /// </summary>
    /// <param name="id">Model id.</param>
    /// <param name="client">REST client.</param>
    protected Model(string id, RestClient client)
    {
        this.Id = id;
        this.Client = client;
    }

    /// <summary>
    /// Gets rest client instance.
    /// </summary>
    protected RestClient Client { get; }

    /// <summary>
    /// Gets model identity.
    /// </summary>
    public string Id { get; }

    /// <summary>
    /// Whether model is accessed via llama-server in router mode
    /// when model related requests must always use model id.
    /// </summary>
    public bool IsRouted { get; init; }

    /// <summary>
    /// Gets model's input modalities.
    /// </summary>
    public Modalities InputModalities { get; internal set; }

    /// <summary>
    /// Gets model's output modalities.
    /// </summary>
    public Modalities OutputModalities { get; internal set; }

    /// <summary>
    /// Trained/supported context length.
    /// </summary>
    public int ContextLengthTrained { get; internal set; }

    /// <summary>
    /// Effective context length.
    /// </summary>
    public int ContextLength { get; internal set; }

    /// <summary>
    /// Loads model.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Task representing async operation.</returns>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        // Successful response means that async model loading has started.
        // We get back 400 if model is already running or 503 if model is loading.
        // TODO: trace response
        await this.Client.SendAsync<SuccessResponseDto>(
            HttpMethod.Post,
            "models/load",
            new { model = this.Id },
            ensureSuccess: false,
            cancellationToken).ConfigureAwait(false);

        // TODO: add load timeout?
        // In either case we should poll models props endpoint until model is loaded and ready.
        // We also need to update model properties/settings that were unavailable during discovery.
        while (true)
        {
            JsonResponse<JsonElement> jsonResponse = await this.Client.SendWithJsonAsync<JsonElement>(
                HttpMethod.Get,
                $"props?model={this.Id}",
                body: null,
                ensureSuccess: false,
                cancellationToken).ConfigureAwait(false);

            if (jsonResponse.Status == HttpStatusCode.OK)
            {
                ModelPropsDto props = jsonResponse.Value.Deserialize<ModelPropsDto>() ??
                                      throw new LLamaServerException("Error parsing model props json response.", jsonResponse.Json);
                this.SetModelProperties(props);
                break;
            }

            ErrorResponseDto response = jsonResponse.Value.Deserialize<ErrorResponseDto>() ??
                                     throw new LLamaServerException("Error parsing error json response.", jsonResponse.Json);
            if (response.Error.Code == 503 &&
                response.Error.Message.Equals("Loading model", StringComparison.OrdinalIgnoreCase))
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                throw new LLamaServerException($"Error loading '{this.Id}': HTTP/{response.Error.Code}, {response.Error.Message}.");
            }
        }
    }

    /// <summary>
    /// Unloads model.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Task representing async operation.</returns>
    public async Task UnloadAsync(CancellationToken cancellationToken = default)
    {
        JsonResponse<JsonElement> json = await this.Client.SendWithJsonAsync<JsonElement>(
            HttpMethod.Post,
            "models/unload",
            new { model = this.Id },
            ensureSuccess: false,
            cancellationToken).ConfigureAwait(false);

        if (json.Status == HttpStatusCode.OK && json.Value.TryGetProperty("success", out JsonElement elem))
        {
            if (elem.GetBoolean())
            {
                return;
            }

            throw new LLamaServerException($"Error unloading model '{this.Id}'.");
        }

        ErrorResponseDto? response = json.Value.Deserialize<ErrorResponseDto>();
        if (response is null)
        {
            throw new LLamaServerException($"Error unloading model '{this.Id}': unexpected json response.", json.Json);
        }
        
        if (response.Error.Code != 400 && !response.Error.Message.Equals("model is not running", StringComparison.OrdinalIgnoreCase))
        {
            throw new LLamaServerException($"Error unloading model '{this.Id}'. HTTP/{response.Error.Code} {response.Error.Message}");
        }
    }

    /// <summary>
    /// Indicates whether the current object is equal to another object of the same type.
    /// </summary>
    /// <param name="other">An object to compare with this object.</param>
    /// <returns>
    /// <see langword="true" /> if the current object is equal to the <paramref name="other" /> parameter; otherwise, <see langword="false" />.</returns>
    public bool Equals(Model? other)
    {
        return this.CompareTo(other) == 0;
    }

    /// <summary>
    /// Compares the current instance with another object of the same type and returns
    /// an integer that indicates whether the current instance precedes, follows, or
    /// occurs in the same position in the sort order as the other object.
    /// </summary>
    /// <param name="other">An object to compare with this instance.</param>
    /// <returns>A value that indicates the relative order of the objects being compared.</returns>
    public int CompareTo(Model? other)
    {
        return other is null ? 1 : this.Id.CompareTo(other.Id, StringComparison.Ordinal);
    }

    /// <summary>
    /// Determines whether the specified object is equal to the current object.
    /// </summary>
    /// <param name="obj">The object to compare with the current object.</param>
    /// <returns><see langword="true" /> if the specified object  is equal to the current object; otherwise, <see langword="false" />.</returns>
    public override bool Equals(object? obj)
    {
        return this.Equals(obj as Model);
    }

    /// <summary>
    /// Serves as the default hash function.
    /// </summary>
    /// <returns>A hash code for the current object.</returns>
    public override int GetHashCode()
    {
        return this.Id.GetHashCode(StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns a string that represents the current object.
    /// </summary>
    /// <returns>A string that represents the current object.</returns>
    public override string ToString()
    {
        return this.Id;
    }

    /// <summary>
    /// Sets loaded model properties.
    /// </summary>
    /// <param name="props">Response returned by the /props endpoint.</param>
    internal virtual void SetModelProperties(ModelPropsDto props)
    {
        // TODO:
    }
}
using System.Text.Json;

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
    /// Whether model is loaded.
    /// </summary>
    public bool IsLoaded { get; internal set; }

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
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        throw new NotImplementedException();
    }

    /// <summary>
    /// Unloads model.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Task representing async operation.</returns>
    public async Task UnloadAsync(CancellationToken cancellationToken)
    {
        throw new NotImplementedException();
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
    /// Parses loaded model properties.
    /// </summary>
    /// <param name="response">Response returned by the /props endpoint.</param>
    protected virtual void ParseModelPropsResponse(JsonDocument response)
    {
        // TODO:
    }
}
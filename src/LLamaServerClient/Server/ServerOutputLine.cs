namespace LLamaServerClient.Server;

/// <summary>
/// Contains one immutable console line or fragment from an owned llama-server process.
/// </summary>
public sealed class ServerOutputLine
{
    internal ServerOutputLine(ServerOutputStream stream, string text, bool isPartial = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        this.Stream = stream;
        this.Text = text;
        this.IsPartial = isPartial;
    }

    /// <summary>
    /// Gets the child process stream that produced this notification.
    /// </summary>
    public ServerOutputStream Stream { get; }

    /// <summary>
    /// Gets the exact line or fragment text without its line delimiter. Blank lines have empty text.
    /// </summary>
    public string Text { get; }

    /// <summary>
    /// Gets whether this fragment continues in a later notification from the same stream.
    /// </summary>
    /// <remarks>The final fragment of a long line has a false value.</remarks>
    public bool IsPartial { get; }
}
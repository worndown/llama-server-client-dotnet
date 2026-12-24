namespace LLamaServerClient.Server;

/// <summary>
/// Identifies the child process stream that produced a console output notification.
/// </summary>
public enum ServerOutputStream
{
    /// <summary>
    /// The child process's standard output stream.
    /// </summary>
    StandardOutput,

    /// <summary>
    /// The child process's standard error stream.
    /// </summary>
    StandardError
}
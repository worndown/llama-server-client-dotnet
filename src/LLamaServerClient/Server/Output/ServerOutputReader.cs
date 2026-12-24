using System.Text;

namespace LLamaServerClient.Server.Output;

/// <summary>
/// Decodes one pipe incrementally and bounds fragments without splitting surrogate pairs.
/// </summary>
internal static class ServerOutputReader
{
    internal const int MaximumFragmentLength = 16384;

    internal static async Task ReadAsync(StreamReader reader, ServerOutputStream stream,
        ServerOutputDispatcher dispatcher, CancellationToken cancellationToken,
        Func<StreamReader, Memory<char>, CancellationToken, ValueTask<int>>? read = null)
    {
        char[] buffer = new char[4096];
        StringBuilder fragment = new();
        bool carriageReturn = false;
        while (true)
        {
            int count = await (read is null
                ? reader.ReadAsync(buffer.AsMemory(), cancellationToken)
                : read(reader, buffer.AsMemory(), cancellationToken)).ConfigureAwait(false);
            if (count == 0)
            {
                break;
            }

            if (!dispatcher.HasObserver)
            {
                continue;
            }

            for (int i = 0; i < count; i++)
            {
                char character = buffer[i];
                if (carriageReturn)
                {
                    carriageReturn = false;
                    if (character == '\n')
                    {
                        continue;
                    }
                }

                if (character is '\r' or '\n')
                {
                    dispatcher.Post(new ServerOutputLine(stream, fragment.ToString()));
                    fragment.Clear();
                    carriageReturn = character == '\r';
                    continue;
                }

                fragment.Append(character);
                if (fragment.Length > MaximumFragmentLength)
                {
                    int length = char.IsHighSurrogate(fragment[MaximumFragmentLength - 1]) &&
                                 char.IsLowSurrogate(fragment[MaximumFragmentLength])
                        ? MaximumFragmentLength - 1
                        : MaximumFragmentLength;
                    dispatcher.Post(new ServerOutputLine(stream, fragment.ToString(0, length), isPartial: true));
                    fragment.Remove(0, length);
                }
            }
        }

        if (dispatcher.HasObserver && fragment.Length != 0)
        {
            dispatcher.Post(new ServerOutputLine(stream, fragment.ToString()));
        }
    }
}
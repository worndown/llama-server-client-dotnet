namespace LLamaServerClient;

using LLamaServerClient.DTO;

internal static class Util
{
    /// <summary>
    /// Converts string model status to status enum.
    /// </summary>
    /// <param name="status">String status.</param>
    /// <returns>Status enumeration value.</returns>
    public static ModelStatus ConvertModelStatus(string status)
    {
        return Enum.TryParse(status, true, out ModelStatus result)
            ? result
            : ModelStatus.Unknown;
    }

    /// <summary>
    /// Converts list of string modalities to modalities flags.
    /// </summary>
    /// <param name="modalities">List of modalities to convert.</param>
    /// <returns>Modalities flags.</returns>
    public static Modalities ConvertModalities(string[]? modalities)
    {
        Modalities result = Modalities.Unknown;
        if (modalities is not null)
        {
            foreach (string modality in modalities)
            {
                if (Enum.TryParse(modality, true, out Modalities value))
                {
                    result |= value;
                }
                else
                {
                    throw new ArgumentException($"Unsupported modality '{modality}'.", nameof(modalities));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Converts modalities DTO to modalities flag.
    /// </summary>
    /// <param name="modalities">DTO to converts.</param>
    /// <returns>Modalities flags.</returns>
    public static Modalities ConvertModalities(ModalitiesDto modalities)
    {
        Modalities result = Modalities.Text;
        if (modalities.Vision)
        {
            result |= Modalities.Image;
        }

        if (modalities.Audio)
        {
            result |= Modalities.Audio;
        }

        if (modalities.Video)
        {
            result |= Modalities.Video;
        }

        return result;
    }
}


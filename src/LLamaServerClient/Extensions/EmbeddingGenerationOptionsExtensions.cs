using Microsoft.Extensions.AI;

namespace LLamaServerClient.Extensions;

/// <summary>
/// Provides typed access to native embedding generation options.
/// </summary>
public static class EmbeddingGenerationOptionsExtensions
{
    internal const string NormalizationKey = "embd_normalize";

    extension(EmbeddingGenerationOptions options)
    {
        /// <summary>
        /// Gets or sets the server's embd_normalize value, or null to retain its configured default.
        /// Accepts -1, 0, 1, 2, and integers greater than 2; normalization is performed by the server.
        /// </summary>
        /// <remarks>
        /// Stores the value in AdditionalProperties["embd_normalize"]. Setting null removes the key.
        /// Use -1 to disable normalization or 2 to request L2 normalization. Pooling remains a server setting.
        /// The getter validates values supplied directly through AdditionalProperties.
        /// </remarks>
        /// <exception cref="ArgumentNullException">options is null.</exception>
        /// <exception cref="ArgumentException">The stored value is neither null nor an Int32.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The value is less than -1.</exception>
        public int? Normalization
        {
            get
            {
                ArgumentNullException.ThrowIfNull(options);
                if (options.AdditionalProperties is not { } properties || !properties.TryGetValue(NormalizationKey, out object? value))
                {
                    return null;
                }

                return value switch
                {
                    null => null,
                    int number => ValidateNormalization(number),
                    _ => throw new ArgumentException("embd_normalize must be null or an Int32.", nameof(options))
                };
            }
            set
            {
                ArgumentNullException.ThrowIfNull(options);
                ValidateNormalization(value);
                if (value is { } number)
                {
                    (options.AdditionalProperties ??= new AdditionalPropertiesDictionary())[NormalizationKey] = number;
                }
                else
                {
                    options.AdditionalProperties?.Remove(NormalizationKey);
                }
            }
        }
    }

    internal static int? ValidateNormalization(int? value)
    {
        if (value < -1)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "Normalization must be at least -1.");
        }

        return value;
    }
}
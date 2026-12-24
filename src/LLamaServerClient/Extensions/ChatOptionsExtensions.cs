using Microsoft.Extensions.AI;

namespace LLamaServerClient.Extensions;

/// <summary>
/// Provides typed access to native chat options.
/// </summary>
public static class ChatOptionsExtensions
{
    internal const string MinPKey = "min_p";

    extension(ChatOptions options)
    {
        /// <summary>
        /// Gets or sets the minimum token probability relative to the most likely token,
        /// or null to retain the native request value or server default.
        /// Accepts finite values from 0 through 1.
        /// </summary>
        /// <remarks>
        /// Stores the value in AdditionalProperties["min_p"]. Setting null removes the key.
        /// The getter validates values supplied directly through AdditionalProperties and accepts only Single values.
        /// Native dictionary and raw JSON values are forwarded without invoking this getter.
        /// </remarks>
        /// <exception cref="ArgumentNullException">options is null.</exception>
        /// <exception cref="ArgumentException">The stored value is neither null nor a Single.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The value is nonfinite or outside the range from 0 through 1.</exception>
        public float? MinP
        {
            get
            {
                ArgumentNullException.ThrowIfNull(options);
                if (options.AdditionalProperties is not { } properties || !properties.TryGetValue(MinPKey, out object? value))
                {
                    return null;
                }

                return value switch
                {
                    null => null,
                    float number => ValidateMinP(number),
                    _ => throw new ArgumentException("min_p must be null or a Single.", nameof(options))
                };
            }
            set
            {
                ArgumentNullException.ThrowIfNull(options);
                ValidateMinP(value);
                if (value is { } number)
                {
                    (options.AdditionalProperties ??= new AdditionalPropertiesDictionary())[MinPKey] = number;
                }
                else
                {
                    options.AdditionalProperties?.Remove(MinPKey);
                }
            }
        }
    }

    internal static float? ValidateMinP(float? value)
    {
        if (value is { } number && (!float.IsFinite(number) || number < 0 || number > 1))
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "MinP must be finite and between 0 and 1, inclusive.");
        }

        return value;
    }
}
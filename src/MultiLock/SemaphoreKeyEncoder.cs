using System.Security.Cryptography;
using System.Text;

namespace MultiLock;

/// <summary>
/// Turns a factory name and a runtime key into a semaphore name that every provider accepts.
/// </summary>
/// <remarks>
/// <para>
/// A semaphore name may contain only letters, digits, underscores, hyphens and periods, and the File System
/// provider uses it as a directory name. A runtime key can contain any character. The encoding is:
/// </para>
/// <list type="bullet">
/// <item><description>
/// <c>{factory}.{escaped key}</c>. Letters, digits, underscores and hyphens of the key stay as they are. Each
/// other character becomes a period and two hex digits for each of its UTF-8 bytes, so <c>order:123</c> becomes
/// <c>order.3A123</c>. A period of the key also becomes <c>.2E</c>, so each period after the first one starts
/// an escape. Two different keys never get the same escaped name.
/// </description></item>
/// <item><description>
/// When the escaped name is longer than <see cref="MaxSemaphoreNameLength"/>, the name is
/// <c>{factory}.{start of the escaped key}..{hash}</c>, where the hash is the first 128 bits of the SHA-256 of
/// the key. An escaped name has two periods in a row only right after the factory name (when the key starts with
/// an escaped character). A hashed name has them after its readable part, which is always more than 60
/// characters long, so a hashed name never equals an escaped name.
/// </description></item>
/// </list>
/// <para>
/// The factory name may not contain a period, so the first period always ends the factory name, and two
/// factories never share a semaphore name.
/// </para>
/// </remarks>
internal static class SemaphoreKeyEncoder
{
    /// <summary>
    /// The maximum length of an encoded semaphore name. Shorter than the 255 characters that a semaphore name
    /// may have, so that the File System provider stays within common path length limits.
    /// </summary>
    internal const int MaxSemaphoreNameLength = 200;

    private const char escapeCharacter = '.';
    private const string hashSeparator = "..";
    private const int hashLength = 32;

    // Throws on lone surrogates. A lenient encoder would replace them with U+FFFD, and then two different keys
    // would get the same name.
    private static readonly UTF8Encoding strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Validates the name of a factory.
    /// </summary>
    /// <param name="name">The name to validate.</param>
    /// <param name="paramName">The parameter name for error messages.</param>
    /// <exception cref="ArgumentException">Thrown when the name is invalid.</exception>
    public static void ValidateFactoryName(string name, string paramName = "name")
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Semaphore factory name cannot be null, empty, or whitespace.", paramName);

        if (name.Length > SemaphoreFactoryOptions.MaxNameLength)
            throw new ArgumentException(
                $"Semaphore factory name cannot exceed {SemaphoreFactoryOptions.MaxNameLength} characters.", paramName);

        foreach (char c in name)
        {
            if (!IsUnescaped(c))
                throw new ArgumentException(
                    "Semaphore factory name contains invalid characters. Only alphanumeric characters, underscores and hyphens are allowed.",
                    paramName);
        }
    }

    /// <summary>
    /// Returns the semaphore name of a key.
    /// </summary>
    /// <param name="factoryName">The name of the factory. Must be valid (see <see cref="ValidateFactoryName"/>).</param>
    /// <param name="key">The runtime key.</param>
    /// <returns>A semaphore name that passes <see cref="ParameterValidation.ValidateSemaphoreName"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="key"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="key"/> is empty or whitespace, or contains a lone surrogate.
    /// </exception>
    public static string Encode(string factoryName, string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        byte[] utf8;
        try
        {
            utf8 = strictUtf8.GetBytes(key);
        }
        catch (EncoderFallbackException ex)
        {
            throw new ArgumentException("The key is not a valid UTF-16 string: it contains a lone surrogate.", nameof(key), ex);
        }

        var builder = new StringBuilder(factoryName.Length + 1 + utf8.Length);
        builder.Append(factoryName).Append(escapeCharacter);

        foreach (byte b in utf8)
        {
            // Bytes below 0x80 are ASCII characters. All bytes of a multi-byte character are 0x80 or above.
            if (b < 0x80 && IsUnescaped((char)b))
                builder.Append((char)b);
            else
                builder.Append(escapeCharacter).Append(b.ToString("X2"));
        }

        if (builder.Length <= MaxSemaphoreNameLength)
            return builder.ToString();

        return Hashed(builder, factoryName.Length + 1, utf8);
    }

    private static string Hashed(StringBuilder escaped, int keyStart, byte[] utf8)
    {
        string hash = Convert.ToHexStringLower(SHA256.HashData(utf8), 0, hashLength / 2);

        // Keep the start of the escaped key, so that a person can still see which key it is.
        int prefixLength = MaxSemaphoreNameLength - hashSeparator.Length - hashLength;
        string prefix = escaped.ToString(0, prefixLength);

        // Do not end the readable part inside an escape.
        int lastEscape = prefix.LastIndexOf(escapeCharacter);
        if (lastEscape >= keyStart && lastEscape > prefix.Length - 3)
            prefix = prefix[..lastEscape];

        return prefix + hashSeparator + hash;
    }

    private static bool IsUnescaped(char c) =>
        c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-';
}

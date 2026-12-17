namespace DexTor.Contracts;

/// <summary>Which image file names from the release index may become a file in the cache.</summary>
/// <remarks>
/// The name is the last segment of the address in lastversion.link - text from the server - and
/// it is joined to the cache folder to make a local path. So before it is used it must be a
/// plain file name and nothing else: letters, digits, dot, underscore and hyphen, an
/// <c>.iso</c> extension, no path separators, no drive or stream colon, no device name that
/// Windows would open instead of a file.
/// </remarks>
public static class ImageFileName
{
    /// <summary>The only extension an image is published with.</summary>
    public const string Extension = ".iso";

    /// <summary>Far longer than any release name, far shorter than a path limit.</summary>
    public const int MaxLength = 96;

    private static readonly string[] ReservedDeviceNames =
    [
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    ];

    /// <summary>Whether <paramref name="fileName"/> may name the image in the cache folder.</summary>
    public static bool IsAcceptable(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName) || fileName.Length > MaxLength)
        {
            return false;
        }

        if (!fileName.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) || fileName.Length == Extension.Length)
        {
            return false;
        }

        // A name starts with a letter or a digit: no hidden files, no option-like names.
        if (!char.IsAsciiLetterOrDigit(fileName[0]))
        {
            return false;
        }

        foreach (var c in fileName)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))
            {
                return false;
            }
        }

        if (fileName.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        // Windows resolves "NUL.iso" and "COM1.anything.iso" to the device.
        var stem = fileName[..fileName.IndexOf('.', StringComparison.Ordinal)];
        return !ReservedDeviceNames.Contains(stem, StringComparer.OrdinalIgnoreCase);
    }
}

namespace PhotoApp.Api.Photos;

// Names (keys) of stored photo files. The same rules apply to every storage provider, so a key that is valid
// on the local disk is also valid in cloud storage, and keys can never be used to reach other files.
//
// A key is one flat file name, for example "9a1ccf3801724e7f8a1ae420004be881.jpg" or its thumbnail
// "9a1ccf3801724e7f8a1ae420004be881_thumb.jpg". The test fixtures use names like "seed-2.png".
// Keys are created only by the application (NewKey) or read from the database; they never come from a request.
public static class PhotoFileNames
{
    public const int MaxKeyLength = 200;

    // Device names that Windows treats specially, even with an extension (for example "CON.png").
    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    // A new random key for an uploaded photo. The original file name is never used.
    public static string NewKey(string format)
    {
        return $"{Guid.NewGuid():N}.{format.ToLowerInvariant()}";
    }

    // The thumbnail's key comes from the photo's own key, so it needs no database column.
    // Unchanged from before: "abc.png" -> "abc_thumb.jpg".
    public static string ThumbnailKey(string key)
    {
        EnsureValid(key);
        return $"{Path.GetFileNameWithoutExtension(key)}_thumb.jpg";
    }

    public static bool IsValidKey(string? key)
    {
        return GetProblem(key) is null;
    }

    public static void EnsureValid(string? key)
    {
        var problem = GetProblem(key);

        if (problem is not null)
        {
            throw new InvalidPhotoKeyException(problem);
        }
    }

    // Returns why the key is not allowed, or null if it is fine.
    // Allowed: 1 to 200 characters, only A-Z, a-z, 0-9, '.', '_' and '-', starting with a letter or digit.
    // Because '/', '\', ':' and spaces are not allowed characters, absolute paths, folders, drive letters
    // (C:), alternate data streams (file:stream) and trailing spaces are all impossible.
    private static string? GetProblem(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return "the key is empty";
        }

        if (key.Length > MaxKeyLength)
        {
            return $"the key is longer than {MaxKeyLength} characters";
        }

        if (!char.IsAsciiLetterOrDigit(key[0]))
        {
            return "the key must start with a letter or digit";
        }

        foreach (var c in key)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))
            {
                return "the key contains a character that is not allowed (folders, drives and spaces are not allowed)";
            }
        }

        if (key.Contains(".."))
        {
            return "the key contains '..'";
        }

        if (key.EndsWith('.'))
        {
            return "the key ends with a dot";
        }

        var nameBeforeFirstDot = key.Split('.')[0];

        if (ReservedWindowsNames.Contains(nameBeforeFirstDot))
        {
            return "the key is a reserved Windows device name";
        }

        return null;
    }
}

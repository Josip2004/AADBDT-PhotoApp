namespace PhotoApp.Api.Photos;

public static class PhotoFileNames
{
    public const int MaxKeyLength = 200;

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static string NewKey(string format)
    {
        return $"{Guid.NewGuid():N}.{format.ToLowerInvariant()}";
    }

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

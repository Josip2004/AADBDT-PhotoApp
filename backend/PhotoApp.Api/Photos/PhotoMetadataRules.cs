namespace PhotoApp.Api.Photos;

// The rules for descriptions and hashtags, shared by upload, editing and search.
public static class PhotoMetadataRules
{
    public const int MaxDescriptionLength = 1000;
    public const int MaxHashtags = 20;
    public const int MaxHashtagLength = 50;

    // "#Sunset", "sunset" and " SUNSET " all become one hashtag: "sunset".
    public static string NormalizeHashtag(string hashtag)
    {
        return hashtag.Trim().TrimStart('#').Normalize().ToLowerInvariant();
    }

    // Removes empty values and duplicates. The sorted order is used when saving hashtags.
    public static List<string> NormalizeHashtags(List<string>? hashtags)
    {
        if (hashtags is null)
        {
            return new List<string>();
        }

        return hashtags
            .Where(hashtag => !string.IsNullOrWhiteSpace(hashtag))
            .Select(NormalizeHashtag)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    public static bool IsValidHashtag(string hashtag)
    {
        return hashtag.Length > 0
            && hashtag.Length <= MaxHashtagLength
            && hashtag.All(c => char.IsLetterOrDigit(c) || c == '_');
    }

    // Returns an error message, or null if the description is valid.
    public static string? ValidateDescription(string description)
    {
        if (description.Length == 0)
        {
            return "Description is required.";
        }

        if (description.Length > MaxDescriptionLength)
        {
            return $"Description can have at most {MaxDescriptionLength} characters.";
        }

        if (description.Any(c => char.IsControl(c) && c != '\n' && c != '\r' && c != '\t'))
        {
            return "Description contains invalid characters.";
        }

        return null;
    }

    // Returns an error message, or null if the normalized hashtags are valid.
    public static string? ValidateHashtags(List<string> hashtags)
    {
        if (hashtags.Count > MaxHashtags)
        {
            return $"A photo can have at most {MaxHashtags} hashtags.";
        }

        if (!hashtags.All(IsValidHashtag))
        {
            return $"Hashtags can contain only letters, digits and underscores, up to {MaxHashtagLength} characters each.";
        }

        return null;
    }
}

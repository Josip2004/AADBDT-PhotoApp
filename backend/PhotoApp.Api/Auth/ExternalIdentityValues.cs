using System.Text.Json;

namespace PhotoApp.Api.Auth;

// Small checks shared by the adapters and ExternalLoginService. Provider data is never trusted as it is:
// anything with an unexpected type, length or character is treated as missing.
public static class ExternalIdentityValues
{
    public const int MaxKeyLength = 255;
    public const int MaxEmailLength = 256;
    public const int MaxDisplayNameLength = 100;

    // GitHub's private commit addresses, such as 12345+name@users.noreply.github.com. They cannot receive email.
    public const string GitHubNoReplyDomain = "users.noreply.github.com";

    // A provider user ID: printable ASCII without spaces, at most 255 characters.
    public static bool IsValidKey(string? key) =>
        !string.IsNullOrEmpty(key) && key.Length <= MaxKeyLength && key.All(c => c > ' ' && c < 127);

    // The string value of a JSON property, or null when it is missing or not a string.
    public static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    // True only for a real JSON true. A string "true", 1 or a missing value is not a verified email.
    public static bool IsTrue(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    // A plausible email address, or null. Identity validates the address again when an account is created.
    public static string? CleanEmail(string? email)
    {
        if (string.IsNullOrEmpty(email) || email.Length > MaxEmailLength || !email.All(c => c > ' ' && c != 127))
        {
            return null;
        }

        var at = email.IndexOf('@');
        return at > 0 && at == email.LastIndexOf('@') && at < email.Length - 1 ? email : null;
    }

    // A name for display only: control characters removed, shortened.
    public static string? CleanDisplayName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var text = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return text.Length == 0 ? null : text.Length > MaxDisplayNameLength ? text[..MaxDisplayNameLength] : text;
    }

    public static bool IsGitHubNoReply(string email) =>
        email.EndsWith("@" + GitHubNoReplyDomain, StringComparison.OrdinalIgnoreCase)
        || email.EndsWith("." + GitHubNoReplyDomain, StringComparison.OrdinalIgnoreCase);
}

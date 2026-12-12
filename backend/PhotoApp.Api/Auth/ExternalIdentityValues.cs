using System.Text.Json;

namespace PhotoApp.Api.Auth;

public static class ExternalIdentityValues
{
    public const int MaxKeyLength = 255;
    public const int MaxEmailLength = 256;
    public const int MaxDisplayNameLength = 100;

    public const string GitHubNoReplyDomain = "users.noreply.github.com";

    public static bool IsValidKey(string? key) =>
        !string.IsNullOrEmpty(key) && key.Length <= MaxKeyLength && key.All(c => c > ' ' && c < 127);

    public static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static bool IsTrue(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    public static string? CleanEmail(string? email)
    {
        if (string.IsNullOrEmpty(email) || email.Length > MaxEmailLength || !email.All(c => c > ' ' && c != 127))
        {
            return null;
        }

        var at = email.IndexOf('@');
        return at > 0 && at == email.LastIndexOf('@') && at < email.Length - 1 ? email : null;
    }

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

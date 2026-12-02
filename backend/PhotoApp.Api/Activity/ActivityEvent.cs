namespace PhotoApp.Api.Activity;

// Observer pattern: the event data that the publisher sends to every observer.
public class ActivityEvent
{
    public const int MaxDetailsLength = 500;

    public string? UserId { get; init; }

    public string ActorRole { get; init; } = ActorRoles.Anonymous;

    public string Action { get; init; } = "";

    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;

    public bool IsSuccessful { get; init; }

    public int StatusCode { get; init; }

    public string? TargetType { get; init; }

    public string? TargetId { get; init; }

    public string? Details { get; init; }

    // Details are always short, single-line text, so a long or strange value cannot fill the log.
    public static string? CleanDetails(string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
        {
            return null;
        }

        var text = new string(details.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();

        return text.Length > MaxDetailsLength ? text[..MaxDetailsLength] : text;
    }
}

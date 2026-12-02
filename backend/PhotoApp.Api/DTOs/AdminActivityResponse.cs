namespace PhotoApp.Api.DTOs;

public class AdminActivityResponse
{
    public long Id { get; set; }

    public DateTime TimestampUtc { get; set; }

    // Who did it. Both are null for anonymous visitors and for the application itself.
    public string? UserId { get; set; }

    // The user's current email, looked up when the list is read. The saved UserId never changes.
    public string? ActorEmail { get; set; }

    public string ActorRole { get; set; } = "";

    public string Action { get; set; } = "";

    public bool IsSuccessful { get; set; }

    public int StatusCode { get; set; }

    // What it was done to.
    public string? TargetType { get; set; }

    public string? TargetId { get; set; }

    public string? Details { get; set; }
}

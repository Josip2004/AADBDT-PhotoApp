namespace PhotoApp.Api.Models;

// One logged action: who did it, when, and what was done.
// There are no foreign keys, so the record stays even after the user or photo it mentions is deleted.
public class ActivityLog
{
    public long Id { get; set; }

    // The user who did the action. Null for anonymous visitors and for actions of the application itself.
    public string? UserId { get; set; }

    // Anonymous, User, Admin or System (see ActorRoles).
    public string ActorRole { get; set; } = "";

    // A fixed name from ActivityActions, for example "photo.upload".
    public string Action { get; set; } = "";

    public DateTime TimestampUtc { get; set; }

    public bool IsSuccessful { get; set; }

    // The HTTP status code of the response. Actions of the application itself use 200.
    public int StatusCode { get; set; }

    // What the action was done to, for example "Photo" and "15", or "User" and a user ID.
    public string? TargetType { get; set; }

    public string? TargetId { get; set; }

    // A short, safe description written by the application. Never request bodies, passwords or tokens.
    public string? Details { get; set; }
}

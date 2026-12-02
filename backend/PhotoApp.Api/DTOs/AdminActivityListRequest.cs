namespace PhotoApp.Api.DTOs;

// GET /api/admin/activities. All filters are optional.
public class AdminActivityListRequest : AdminPageRequest
{
    // The user who did the actions.
    public string? UserId { get; set; }

    // One of the names in ActivityActions, for example "photo.upload".
    public string? Action { get; set; }

    // Anonymous, User, Admin or System. "Anonymous" shows the actions of visitors who were not logged in.
    public string? ActorRole { get; set; }

    public DateTime? DateFrom { get; set; }

    public DateTime? DateTo { get; set; }

    public bool? IsSuccessful { get; set; }
}

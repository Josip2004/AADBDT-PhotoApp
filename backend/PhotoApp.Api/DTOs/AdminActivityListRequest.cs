namespace PhotoApp.Api.DTOs;

public class AdminActivityListRequest : AdminPageRequest
{
    public string? UserId { get; set; }

    public string? Action { get; set; }

    public string? ActorRole { get; set; }

    public DateTime? DateFrom { get; set; }

    public DateTime? DateTo { get; set; }

    public bool? IsSuccessful { get; set; }
}

namespace PhotoApp.Api.DTOs;

public class AdminPhotoListRequest : AdminPageRequest
{
    public string? OwnerId { get; set; }
}

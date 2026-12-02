namespace PhotoApp.Api.DTOs;

// GET /api/admin/photos. OwnerId shows only the photos of one user.
public class AdminPhotoListRequest : AdminPageRequest
{
    public string? OwnerId { get; set; }
}

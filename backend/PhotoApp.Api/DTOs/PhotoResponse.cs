namespace PhotoApp.Api.DTOs;

// A photo as shown publicly. The nullable fields stay null on old text-only photos.
public class PhotoResponse
{
    public int Id { get; set; }

    public string Description { get; set; } = "";

    public string Author { get; set; } = "";

    public DateTime? UploadedAtUtc { get; set; }

    public List<string> Hashtags { get; set; } = new();

    public long? OriginalFileSizeBytes { get; set; }

    public string? ImageUrl { get; set; }

    public string? ThumbnailUrl { get; set; }

    // True when the user who sent the request owns this photo. It only decides whether
    // the frontend shows the Edit button. PUT /api/photos/{id} checks the owner itself.
    public bool IsOwner { get; set; }
}

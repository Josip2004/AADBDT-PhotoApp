namespace PhotoApp.Api.DTOs;

public class AdminPhotoResponse
{
    public int Id { get; set; }

    public string Description { get; set; } = "";

    public string Author { get; set; } = "";

    // Null for old text-only photos, which have no owner.
    public string? OwnerId { get; set; }

    public string? OwnerEmail { get; set; }

    public DateTime? UploadedAtUtc { get; set; }

    public List<string> Hashtags { get; set; } = new();

    public long? StoredFileSizeBytes { get; set; }

    public string? ImageUrl { get; set; }

    public string? ThumbnailUrl { get; set; }
}

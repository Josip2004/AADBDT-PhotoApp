namespace PhotoApp.Api.DTOs;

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

    public bool IsOwner { get; set; }
}

namespace PhotoApp.Api.DTOs;

public class PhotoUploadResponse
{
    public int Id { get; set; }

    public string Description { get; set; } = "";

    public string Author { get; set; } = "";

    public DateTime UploadedAtUtc { get; set; }

    public string OriginalFileName { get; set; } = "";

    public string OriginalFormat { get; set; } = "";

    public long OriginalFileSizeBytes { get; set; }

    public string StoredFormat { get; set; } = "";

    public long StoredFileSizeBytes { get; set; }

    public int Width { get; set; }

    public int Height { get; set; }

    public List<string> Hashtags { get; set; } = new();

    public string ImageUrl { get; set; } = "";

    public string ThumbnailUrl { get; set; } = "";
}

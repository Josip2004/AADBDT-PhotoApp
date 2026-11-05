namespace PhotoApp.Api.DTOs;

public class PhotoUploadRequest
{
    public IFormFile? File { get; set; }

    public string? Description { get; set; }

    public List<string>? Hashtags { get; set; }

    public int? Width { get; set; }

    public int? Height { get; set; }

    // JPG, PNG or BMP. When missing, the original format is kept.
    public string? Format { get; set; }
}

namespace PhotoApp.Api.DTOs;

// Query options for GET /api/photos/{id}/download/processed. Every option can be left out.
// Values that are not numbers or not true/false are rejected by ASP.NET with 400 Bad Request.
public class PhotoDownloadRequest
{
    // The image is fitted inside this size. It keeps its aspect ratio and is never enlarged.
    public int? Width { get; set; }

    public int? Height { get; set; }

    // JPG, PNG or BMP. When missing, the stored format is kept.
    public string? Format { get; set; }

    public bool? Sepia { get; set; }

    public bool? Blur { get; set; }
}

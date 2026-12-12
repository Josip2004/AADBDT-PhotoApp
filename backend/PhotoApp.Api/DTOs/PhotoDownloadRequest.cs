namespace PhotoApp.Api.DTOs;

public class PhotoDownloadRequest
{
    public int? Width { get; set; }

    public int? Height { get; set; }

    public string? Format { get; set; }

    public bool? Sepia { get; set; }

    public bool? Blur { get; set; }
}

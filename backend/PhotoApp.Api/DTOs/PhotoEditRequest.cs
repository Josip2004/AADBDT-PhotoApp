namespace PhotoApp.Api.DTOs;

public class PhotoEditRequest
{
    public string? Description { get; set; }

    public List<string>? Hashtags { get; set; }
}

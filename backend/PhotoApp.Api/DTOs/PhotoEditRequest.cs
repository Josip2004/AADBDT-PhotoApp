namespace PhotoApp.Api.DTOs;

// Contains only the fields an owner may change, so other values in the request are ignored.
public class PhotoEditRequest
{
    public string? Description { get; set; }

    public List<string>? Hashtags { get; set; }
}

using PhotoApp.Api.Photos;

namespace PhotoApp.Api.DTOs;

// All filters are optional. A filter that is left out is not applied.
public class PhotoSearchRequest
{
    public string? Hashtag { get; set; }

    public string? Author { get; set; }

    // Original file size in bytes.
    public long? MinSize { get; set; }

    public long? MaxSize { get; set; }

    public DateTime? DateFrom { get; set; }

    public DateTime? DateTo { get; set; }

    public int Page { get; set; } = 1;

    public int PageSize { get; set; } = PhotoQueryService.DefaultPageSize;
}

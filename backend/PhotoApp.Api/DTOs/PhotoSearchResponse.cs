namespace PhotoApp.Api.DTOs;

public class PhotoSearchResponse
{
    public List<PhotoResponse> Items { get; set; } = new();

    public int Page { get; set; }

    public int PageSize { get; set; }

    public int TotalCount { get; set; }

    public int TotalPages { get; set; }
}

using PhotoApp.Api.Photos;

namespace PhotoApp.Api.DTOs;

public class AdminPageRequest
{
    public int Page { get; set; } = 1;

    public int PageSize { get; set; } = PhotoQueryService.DefaultPageSize;
}

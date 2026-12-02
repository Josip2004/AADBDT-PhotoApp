using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Data;
using PhotoApp.Api.DTOs;
using PhotoApp.Api.Models;
using PhotoApp.Api.Photos;

namespace PhotoApp.Api.Admin;

// Read-only photo queries for administrators. Unlike the public gallery,
// the result also shows the owner and the stored file size, but never the storage path.
public class AdminPhotoQueryService
{
    private const int MaxOwnerIdLength = 450;

    private readonly AppDbContext _context;

    public AdminPhotoQueryService(AppDbContext context)
    {
        _context = context;
    }

    public static string? ValidateList(AdminPhotoListRequest request)
    {
        if (request.OwnerId is not null && (request.OwnerId.Length > MaxOwnerIdLength || request.OwnerId.Any(char.IsControl)))
        {
            return "Owner ID is not valid.";
        }

        return AdminUserQueryService.ValidatePage(request);
    }

    public async Task<AdminPagedResponse<AdminPhotoResponse>> GetPhotosAsync(AdminPhotoListRequest request)
    {
        var query = _context.Photos.AsQueryable();

        if (!string.IsNullOrWhiteSpace(request.OwnerId))
        {
            query = query.Where(photo => photo.OwnerId == request.OwnerId);
        }

        var totalCount = await query.CountAsync();

        var items = await ToResponses(PhotoQueryService.OrderNewestFirst(PhotoQueryService.WithCurrentAuthor(_context, query))
                .Skip((request.Page - 1) * request.PageSize)
                .Take(request.PageSize))
            .ToListAsync();

        return new AdminPagedResponse<AdminPhotoResponse>
        {
            Items = items,
            Page = request.Page,
            PageSize = request.PageSize,
            TotalCount = totalCount,
            TotalPages = (int)Math.Ceiling(totalCount / (double)request.PageSize)
        };
    }

    public async Task<AdminPhotoResponse?> GetPhotoAsync(int photoId)
    {
        return await ToResponses(PhotoQueryService.WithCurrentAuthor(_context, _context.Photos.Where(photo => photo.Id == photoId))).FirstOrDefaultAsync();
    }

    // The author is the same name the public gallery shows (see PhotoQueryService.WithCurrentAuthor).
    private IQueryable<AdminPhotoResponse> ToResponses(IQueryable<PhotoWithAuthor> query)
    {
        return query.Select(item => new AdminPhotoResponse
        {
            Id = item.Photo.Id,
            Description = item.Photo.Description,
            Author = item.Author,
            OwnerId = item.Photo.OwnerId,
            OwnerEmail = _context.Users.Where(u => u.Id == item.Photo.OwnerId).Select(u => u.Email).FirstOrDefault(),
            UploadedAtUtc = item.Photo.UploadedAtUtc,
            Hashtags = _context.PhotoHashtags
                .Where(link => link.PhotoId == item.Photo.Id)
                .Join(_context.Hashtags, link => link.HashtagId, hashtag => hashtag.Id, (link, hashtag) => hashtag.Name)
                .OrderBy(name => name)
                .ToList(),
            StoredFileSizeBytes = item.Photo.StoredFileSizeBytes,
            ImageUrl = item.Photo.StoredFilePath != null ? PhotoUrls.Image(item.Photo.Id) : null,
            ThumbnailUrl = item.Photo.StoredFilePath != null ? PhotoUrls.Thumbnail(item.Photo.Id) : null
        });
    }
}

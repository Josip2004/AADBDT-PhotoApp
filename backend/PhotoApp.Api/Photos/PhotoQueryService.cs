using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Data;
using PhotoApp.Api.DTOs;
using PhotoApp.Api.Models;

namespace PhotoApp.Api.Photos;

// Read-only queries for the public gallery and search. Only metadata is read, never image files.
public class PhotoQueryService
{
    public const int GallerySize = 10;
    public const int DefaultPageSize = 10;
    public const int MaxPageSize = 50;

    // Keeps (page - 1) * pageSize far below the largest int value.
    public const int MaxPage = 1_000_000;

    private const int MaxAuthorLength = 256;
    private const int MinYear = 2000;
    private const int MaxYear = 2100;

    private readonly AppDbContext _context;

    public PhotoQueryService(AppDbContext context)
    {
        _context = context;
    }

    // currentUserId is null for anonymous visitors.
    public async Task<List<PhotoResponse>> GetLatestAsync(string? currentUserId)
    {
        return await ToResponses(OrderNewestFirst(_context.Photos).Take(GallerySize), currentUserId).ToListAsync();
    }

    public async Task<PhotoResponse?> GetByIdAsync(int id, string? currentUserId)
    {
        return await ToResponses(_context.Photos.Where(photo => photo.Id == id), currentUserId).FirstOrDefaultAsync();
    }

    // Returns an error message, or null if the search values are valid.
    public static string? ValidateSearch(PhotoSearchRequest request)
    {
        if (request.Page < 1 || request.Page > MaxPage)
        {
            return $"Page must be between 1 and {MaxPage}.";
        }

        if (request.PageSize < 1 || request.PageSize > MaxPageSize)
        {
            return $"Page size must be between 1 and {MaxPageSize}.";
        }

        if (request.Hashtag is not null && !PhotoMetadataRules.IsValidHashtag(PhotoMetadataRules.NormalizeHashtag(request.Hashtag)))
        {
            return $"Hashtags can contain only letters, digits and underscores, up to {PhotoMetadataRules.MaxHashtagLength} characters.";
        }

        if (request.Author is not null && (request.Author.Length > MaxAuthorLength || request.Author.Any(char.IsControl)))
        {
            return $"Author must be plain text of at most {MaxAuthorLength} characters.";
        }

        if (request.MinSize < 0 || request.MaxSize < 0)
        {
            return "File sizes cannot be negative.";
        }

        if (request.MinSize > request.MaxSize)
        {
            return "Minimum size cannot be larger than maximum size.";
        }

        if (!IsValidDate(request.DateFrom) || !IsValidDate(request.DateTo))
        {
            return $"Dates must be between the years {MinYear} and {MaxYear}.";
        }

        if (request.DateFrom is not null && request.DateTo is not null && ToUtc(request.DateFrom.Value) > ToUtc(request.DateTo.Value))
        {
            return "Start date cannot be after end date.";
        }

        return null;
    }

    public async Task<PhotoSearchResponse> SearchAsync(PhotoSearchRequest request, string? currentUserId)
    {
        var query = ApplyFilters(request);
        var totalCount = await query.CountAsync();

        var items = await ToResponses(OrderNewestFirst(query)
                .Skip((request.Page - 1) * request.PageSize)
                .Take(request.PageSize), currentUserId)
            .ToListAsync();

        return new PhotoSearchResponse
        {
            Items = items,
            Page = request.Page,
            PageSize = request.PageSize,
            TotalCount = totalCount,
            TotalPages = (int)Math.Ceiling(totalCount / (double)request.PageSize)
        };
    }

    // Each filter narrows the same query, so all the chosen filters apply together.
    private IQueryable<Photo> ApplyFilters(PhotoSearchRequest request)
    {
        var query = _context.Photos.AsQueryable();

        if (request.Hashtag is not null)
        {
            var hashtag = PhotoMetadataRules.NormalizeHashtag(request.Hashtag);

            query = query.Where(photo => _context.PhotoHashtags.Any(link =>
                link.PhotoId == photo.Id
                && _context.Hashtags.Any(h => h.Id == link.HashtagId && h.Name == hashtag)));
        }

        if (request.Author is not null)
        {
            // Part of the name is enough, and upper or lower case does not matter.
            var author = request.Author.Trim().ToLower();
            query = query.Where(photo => photo.Author.ToLower().Contains(author));
        }

        if (request.MinSize is not null)
        {
            query = query.Where(photo => photo.OriginalFileSizeBytes >= request.MinSize);
        }

        if (request.MaxSize is not null)
        {
            query = query.Where(photo => photo.OriginalFileSizeBytes <= request.MaxSize);
        }

        if (request.DateFrom is not null)
        {
            var dateFrom = ToUtc(request.DateFrom.Value);
            query = query.Where(photo => photo.UploadedAtUtc >= dateFrom);
        }

        if (request.DateTo is not null)
        {
            var dateTo = ToUtc(request.DateTo.Value);

            // A date without a time, like 2026-11-02, includes that whole day.
            if (dateTo.TimeOfDay == TimeSpan.Zero)
            {
                var nextDay = dateTo.AddDays(1);
                query = query.Where(photo => photo.UploadedAtUtc < nextDay);
            }
            else
            {
                query = query.Where(photo => photo.UploadedAtUtc <= dateTo);
            }
        }

        return query;
    }

    // PostgreSQL would put NULL dates first when sorting from newest to oldest,
    // so old text-only photos are explicitly moved to the end.
    private static IQueryable<Photo> OrderNewestFirst(IQueryable<Photo> query)
    {
        return query
            .OrderBy(photo => photo.UploadedAtUtc == null)
            .ThenByDescending(photo => photo.UploadedAtUtc)
            .ThenByDescending(photo => photo.Id);
    }

    // Selects only public fields, so OwnerId and StoredFilePath never reach the response.
    private IQueryable<PhotoResponse> ToResponses(IQueryable<Photo> query, string? currentUserId)
    {
        return query.Select(photo => new PhotoResponse
        {
            Id = photo.Id,
            Description = photo.Description,
            Author = photo.Author,
            UploadedAtUtc = photo.UploadedAtUtc,
            OriginalFileSizeBytes = photo.OriginalFileSizeBytes,
            Hashtags = _context.PhotoHashtags
                .Where(link => link.PhotoId == photo.Id)
                .Join(_context.Hashtags, link => link.HashtagId, hashtag => hashtag.Id, (link, hashtag) => hashtag.Name)
                .OrderBy(name => name)
                .ToList(),
            ImageUrl = photo.StoredFilePath != null ? PhotoUrls.Image(photo.Id) : null,
            ThumbnailUrl = photo.StoredFilePath != null ? PhotoUrls.Thumbnail(photo.Id) : null,
            IsOwner = currentUserId != null && photo.OwnerId == currentUserId
        });
    }

    private static bool IsValidDate(DateTime? date)
    {
        return date is null || (date.Value.Year >= MinYear && date.Value.Year <= MaxYear);
    }

    // A date without a time zone is treated as UTC, because PostgreSQL requires UTC values here.
    private static DateTime ToUtc(DateTime date)
    {
        return date.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(date, DateTimeKind.Utc)
            : date.ToUniversalTime();
    }
}

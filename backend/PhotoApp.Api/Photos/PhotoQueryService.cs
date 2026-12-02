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
        return await ToResponses(OrderNewestFirst(WithCurrentAuthor(_context, _context.Photos)).Take(GallerySize), currentUserId).ToListAsync();
    }

    public async Task<PhotoResponse?> GetByIdAsync(int id, string? currentUserId)
    {
        return await ToResponses(WithCurrentAuthor(_context, _context.Photos.Where(photo => photo.Id == id)), currentUserId).FirstOrDefaultAsync();
    }

    // Adds the author name that is shown for each photo.
    // A photo of a registered user shows the current name of its owner: the part of the email before the @,
    // the same rule that is used when the photo is uploaded. So after an administrator changes a user's email,
    // all of that user's photos show the new name, without updating any photo rows.
    // Old text-only photos have no owner and keep the author name saved with them.
    // Identity only accepts emails that contain an @, so the name part is never empty.
    public static IQueryable<PhotoWithAuthor> WithCurrentAuthor(AppDbContext context, IQueryable<Photo> photos)
    {
        return photos.Select(photo => new PhotoWithAuthor
        {
            Photo = photo,
            Author = context.Users
                .Where(user => user.Id == photo.OwnerId)
                .Select(user => user.Email!.Substring(0, user.Email.IndexOf("@")))
                .FirstOrDefault() ?? photo.Author
        });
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
    private IQueryable<PhotoWithAuthor> ApplyFilters(PhotoSearchRequest request)
    {
        var query = _context.Photos.AsQueryable();

        if (request.Hashtag is not null)
        {
            var hashtag = PhotoMetadataRules.NormalizeHashtag(request.Hashtag);

            query = query.Where(photo => _context.PhotoHashtags.Any(link =>
                link.PhotoId == photo.Id
                && _context.Hashtags.Any(h => h.Id == link.HashtagId && h.Name == hashtag)));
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

        var withAuthor = WithCurrentAuthor(_context, query);

        if (request.Author is not null)
        {
            // Searches the name that is shown, so it finds a user's photos by their current name.
            // Part of the name is enough, and upper or lower case does not matter.
            var author = request.Author.Trim().ToLower();
            withAuthor = withAuthor.Where(item => item.Author.ToLower().Contains(author));
        }

        return withAuthor;
    }

    // PostgreSQL would put NULL dates first when sorting from newest to oldest,
    // so old text-only photos are explicitly moved to the end. The admin photo list uses the same order.
    public static IQueryable<PhotoWithAuthor> OrderNewestFirst(IQueryable<PhotoWithAuthor> query)
    {
        return query
            .OrderBy(item => item.Photo.UploadedAtUtc == null)
            .ThenByDescending(item => item.Photo.UploadedAtUtc)
            .ThenByDescending(item => item.Photo.Id);
    }

    // Selects only public fields, so OwnerId and StoredFilePath never reach the response.
    private IQueryable<PhotoResponse> ToResponses(IQueryable<PhotoWithAuthor> query, string? currentUserId)
    {
        return query.Select(item => new PhotoResponse
        {
            Id = item.Photo.Id,
            Description = item.Photo.Description,
            Author = item.Author,
            UploadedAtUtc = item.Photo.UploadedAtUtc,
            OriginalFileSizeBytes = item.Photo.OriginalFileSizeBytes,
            Hashtags = _context.PhotoHashtags
                .Where(link => link.PhotoId == item.Photo.Id)
                .Join(_context.Hashtags, link => link.HashtagId, hashtag => hashtag.Id, (link, hashtag) => hashtag.Name)
                .OrderBy(name => name)
                .ToList(),
            ImageUrl = item.Photo.StoredFilePath != null ? PhotoUrls.Image(item.Photo.Id) : null,
            ThumbnailUrl = item.Photo.StoredFilePath != null ? PhotoUrls.Thumbnail(item.Photo.Id) : null,
            IsOwner = currentUserId != null && item.Photo.OwnerId == currentUserId
        });
    }

    // Also used by the admin activity filters.
    public static bool IsValidDate(DateTime? date)
    {
        return date is null || (date.Value.Year >= MinYear && date.Value.Year <= MaxYear);
    }

    // A date without a time zone is treated as UTC, because PostgreSQL requires UTC values here.
    public static DateTime ToUtc(DateTime date)
    {
        return date.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(date, DateTimeKind.Utc)
            : date.ToUniversalTime();
    }
}

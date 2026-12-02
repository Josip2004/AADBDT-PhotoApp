using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Data;
using PhotoApp.Api.DTOs;
using PhotoApp.Api.Models;
using PhotoApp.Api.Subscription;

namespace PhotoApp.Api.Photos;

public class PhotoUploadResult
{
    public int StatusCode { get; set; }

    public string? Error { get; set; }

    public PhotoUploadResponse? Photo { get; set; }
}

public class PhotoUploadService
{
    // Server safety limit for one request, slightly above the largest package limit.
    // The real per-package limit is checked by SubscriptionService.
    public const long MaxRequestBytes = 31_000_000;

    private const int MaxFileNameLength = 255;

    private readonly AppDbContext _context;
    private readonly SubscriptionService _subscriptionService;
    private readonly ImageProcessor _imageProcessor;
    private readonly PhotoStorage _storage;
    private readonly HashtagService _hashtagService;
    private readonly ILogger<PhotoUploadService> _logger;

    public PhotoUploadService(
        AppDbContext context,
        SubscriptionService subscriptionService,
        ImageProcessor imageProcessor,
        PhotoStorage storage,
        HashtagService hashtagService,
        ILogger<PhotoUploadService> logger)
    {
        _context = context;
        _subscriptionService = subscriptionService;
        _imageProcessor = imageProcessor;
        _storage = storage;
        _hashtagService = hashtagService;
        _logger = logger;
    }

    public async Task<PhotoUploadResult> UploadAsync(string userId, string author, PhotoUploadRequest request)
    {
        var description = request.Description?.Trim() ?? "";
        var hashtags = PhotoMetadataRules.NormalizeHashtags(request.Hashtags);
        var outputFormat = request.Format?.Trim().ToUpperInvariant();

        var validationError = Validate(request, description, hashtags, outputFormat);

        if (validationError is not null)
        {
            return Failed(StatusCodes.Status400BadRequest, validationError);
        }

        var file = request.File!;

        // Quick check, so a request that is clearly over the limit does no image work.
        var limitError = await _subscriptionService.CheckUploadLimitsAsync(userId, file.Length);

        if (limitError is not null)
        {
            return Failed(StatusCodes.Status403Forbidden, limitError);
        }

        string? storedPath = null;
        var saved = false;

        try
        {
            string originalFormat;

            await using (var stream = file.OpenReadStream())
            {
                originalFormat = await _imageProcessor.GetFormatAsync(stream);
            }

            var storedFormat = outputFormat ?? originalFormat;
            storedPath = _storage.CreateRelativePath(storedFormat);
            var fullPath = _storage.GetFullPath(storedPath)!;
            int width, height;

            await using (var stream = file.OpenReadStream())
            {
                (width, height) = await _imageProcessor.SaveAsync(stream, originalFormat, fullPath, storedFormat, request.Width, request.Height);
            }

            // The thumbnail is made from the saved file, which is already rotated and has no metadata.
            await using (var stream = File.OpenRead(fullPath))
            {
                var thumbnailPath = _storage.GetFullPath(PhotoStorage.GetThumbnailRelativePath(storedPath))!;
                await _imageProcessor.SaveThumbnailAsync(stream, storedFormat, thumbnailPath);
            }

            var photo = new Photo
            {
                Description = description,
                Author = author,
                OwnerId = userId,
                OriginalFileName = CleanFileName(file.FileName),
                OriginalFormat = originalFormat,
                OriginalFileSizeBytes = file.Length,
                StoredFilePath = storedPath,
                StoredFormat = storedFormat,
                StoredFileSizeBytes = new FileInfo(fullPath).Length,
                Width = width,
                Height = height
            };

            await using var transaction = await _context.Database.BeginTransactionAsync();

            // Simultaneous uploads by the same user wait here, one at a time, so each
            // one counts the photos saved by the others. Different users do not wait.
            await _subscriptionService.LockUserAsync(userId);

            limitError = await _subscriptionService.CheckUploadLimitsAsync(userId, file.Length);

            if (limitError is not null)
            {
                return Failed(StatusCodes.Status403Forbidden, limitError);
            }

            photo.UploadedAtUtc = DateTime.UtcNow;
            _context.Photos.Add(photo);
            await _context.SaveChangesAsync();

            // Counts towards the daily limit. It is in the same transaction as the photo,
            // so either both are saved or neither is, and it stays when the photo is deleted later.
            _context.UploadHistories.Add(new UploadHistory
            {
                UserId = userId,
                PhotoId = photo.Id,
                UploadedAtUtc = photo.UploadedAtUtc.Value
            });
            await _context.SaveChangesAsync();

            await _hashtagService.AddToPhotoAsync(photo.Id, hashtags);

            await transaction.CommitAsync();
            saved = true;

            // A package that became active inside this transaction is reported only now, after the commit.
            await _subscriptionService.PublishCommittedActivationsAsync();

            return new PhotoUploadResult
            {
                StatusCode = StatusCodes.Status201Created,
                Photo = CreateResponse(photo, hashtags)
            };
        }
        catch (InvalidImageException exception)
        {
            return Failed(StatusCodes.Status400BadRequest, exception.Message);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Photo upload failed.");
            return Failed(StatusCodes.Status500InternalServerError, "The photo could not be saved. Please try again.");
        }
        finally
        {
            if (!saved)
            {
                // The transaction was rolled back (or never started), so a package activation inside it did not happen.
                _subscriptionService.DiscardUncommittedActivations();
            }

            if (!saved && storedPath is not null)
            {
                _storage.Delete(storedPath);
                _storage.Delete(PhotoStorage.GetThumbnailRelativePath(storedPath));
            }
        }
    }

    private static string? Validate(PhotoUploadRequest request, string description, List<string> hashtags, string? outputFormat)
    {
        if (request.File is null || request.File.Length == 0)
        {
            return "Please choose an image file.";
        }

        var metadataError = PhotoMetadataRules.ValidateDescription(description) ?? PhotoMetadataRules.ValidateHashtags(hashtags);

        if (metadataError is not null)
        {
            return metadataError;
        }

        if (!IsValidResizeValue(request.Width) || !IsValidResizeValue(request.Height))
        {
            return $"Resize width and height must be between 1 and {ImageProcessor.MaxSideLength}.";
        }

        if (outputFormat is not null && !ImageProcessor.IsSupportedFormat(outputFormat))
        {
            return "Output format must be JPG, PNG or BMP.";
        }

        return null;
    }

    private static bool IsValidResizeValue(int? value)
    {
        return value is null || (value >= 1 && value <= ImageProcessor.MaxSideLength);
    }

    // The original name is only kept as information. It is never used as a storage path.
    private static string CleanFileName(string fileName)
    {
        var name = Path.GetFileName(fileName.Replace('\\', '/'));
        name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();

        if (name.Length == 0)
        {
            return "upload";
        }

        return name.Length > MaxFileNameLength ? name[..MaxFileNameLength] : name;
    }

    private static PhotoUploadResponse CreateResponse(Photo photo, List<string> hashtags)
    {
        return new PhotoUploadResponse
        {
            Id = photo.Id,
            Description = photo.Description,
            Author = photo.Author,
            UploadedAtUtc = photo.UploadedAtUtc!.Value,
            OriginalFileName = photo.OriginalFileName!,
            OriginalFormat = photo.OriginalFormat!,
            OriginalFileSizeBytes = photo.OriginalFileSizeBytes!.Value,
            StoredFormat = photo.StoredFormat!,
            StoredFileSizeBytes = photo.StoredFileSizeBytes!.Value,
            Width = photo.Width!.Value,
            Height = photo.Height!.Value,
            Hashtags = hashtags,
            ImageUrl = PhotoUrls.Image(photo.Id),
            ThumbnailUrl = PhotoUrls.Thumbnail(photo.Id)
        };
    }

    private static PhotoUploadResult Failed(int statusCode, string error)
    {
        return new PhotoUploadResult { StatusCode = statusCode, Error = error };
    }
}

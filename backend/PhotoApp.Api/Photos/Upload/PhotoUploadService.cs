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
    public const long MaxRequestBytes = 31_000_000;

    private const int MaxFileNameLength = 255;

    private static readonly UploadValidationHandler RequestChecks = UploadValidationChain.Create();

    private readonly AppDbContext _context;
    private readonly SubscriptionService _subscriptionService;
    private readonly ImageProcessor _imageProcessor;
    private readonly IPhotoFileWriter _fileWriter;
    private readonly IPhotoFileDeleter _fileDeleter;
    private readonly UploadTempFolder _tempFolder;
    private readonly HashtagService _hashtagService;
    private readonly ILogger<PhotoUploadService> _logger;

    public PhotoUploadService(
        AppDbContext context,
        SubscriptionService subscriptionService,
        ImageProcessor imageProcessor,
        IPhotoFileWriter fileWriter,
        IPhotoFileDeleter fileDeleter,
        UploadTempFolder tempFolder,
        HashtagService hashtagService,
        ILogger<PhotoUploadService> logger)
    {
        _context = context;
        _subscriptionService = subscriptionService;
        _imageProcessor = imageProcessor;
        _fileWriter = fileWriter;
        _fileDeleter = fileDeleter;
        _tempFolder = tempFolder;
        _hashtagService = hashtagService;
        _logger = logger;
    }

    public async Task<PhotoUploadResult> UploadAsync(string userId, string author, PhotoUploadRequest request, CancellationToken cancellationToken = default)
    {
        var description = request.Description?.Trim() ?? "";
        var hashtags = PhotoMetadataRules.NormalizeHashtags(request.Hashtags);
        var outputFormat = request.Format?.Trim().ToUpperInvariant();

        var validationError = RequestChecks.Handle(request);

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

        string? savedImageKey = null;
        string? savedThumbnailKey = null;
        var saved = false;

        try
        {
            string originalFormat;

            await using (var stream = file.OpenReadStream())
            {
                originalFormat = await _imageProcessor.GetFormatAsync(stream);
            }

            var storedFormat = outputFormat ?? originalFormat;
            var imageKey = PhotoFileNames.NewKey(storedFormat);
            var thumbnailKey = PhotoFileNames.ThumbnailKey(imageKey);
            int width, height;
            long storedFileSize;

            await using var encodedImage = _tempFolder.CreateFile();

            await using (var stream = file.OpenReadStream())
            {
                (width, height) = await _imageProcessor.SaveAsync(stream, originalFormat, encodedImage, storedFormat, request.Width, request.Height);
            }

            storedFileSize = encodedImage.Length;

            using var encodedThumbnail = new MemoryStream();
            encodedImage.Position = 0;
            await _imageProcessor.SaveThumbnailAsync(encodedImage, storedFormat, encodedThumbnail);

            cancellationToken.ThrowIfCancellationRequested();
            encodedImage.Position = 0;
            await _fileWriter.SaveAsync(imageKey, encodedImage, ImageProcessor.GetMimeType(storedFormat), cancellationToken);
            savedImageKey = imageKey;

            encodedThumbnail.Position = 0;
            await _fileWriter.SaveAsync(thumbnailKey, encodedThumbnail, ImageProcessor.GetMimeType(ImageProcessor.ThumbnailFormat), cancellationToken);
            savedThumbnailKey = thumbnailKey;

            cancellationToken.ThrowIfCancellationRequested();

            var photo = new Photo
            {
                Description = description,
                Author = author,
                OwnerId = userId,
                OriginalFileName = CleanFileName(file.FileName),
                OriginalFormat = originalFormat,
                OriginalFileSizeBytes = file.Length,
                StoredFilePath = imageKey,
                StoredFormat = storedFormat,
                StoredFileSizeBytes = storedFileSize,
                Width = width,
                Height = height
            };

            await using var transaction = await _context.Database.BeginTransactionAsync();

            await _subscriptionService.LockUserAsync(userId);

            limitError = await _subscriptionService.CheckUploadLimitsAsync(userId, file.Length);

            if (limitError is not null)
            {
                return Failed(StatusCodes.Status403Forbidden, limitError);
            }

            photo.UploadedAtUtc = DateTime.UtcNow;
            _context.Photos.Add(photo);
            await _context.SaveChangesAsync();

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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Failed(StatusCodes.Status499ClientClosedRequest, "The upload was cancelled.");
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
                _subscriptionService.DiscardUncommittedActivations();

                await DeleteSavedFileAsync(savedThumbnailKey);
                await DeleteSavedFileAsync(savedImageKey);
            }
        }
    }

    private async Task DeleteSavedFileAsync(string? key)
    {
        if (key is null)
        {
            return;
        }

        try
        {
            await _fileDeleter.DeleteAsync(key, CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "A file of a failed upload ({Key}) could not be deleted and was left in storage.", key);
        }
    }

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

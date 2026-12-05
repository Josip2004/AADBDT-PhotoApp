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

    // Chain of Responsibility: the request checks (file, description and hashtags, resize values, output format).
    // The handlers keep no data, so one chain is shared by all uploads.
    private static readonly UploadValidationHandler RequestChecks = UploadValidationChain.Create();

    private readonly AppDbContext _context;
    private readonly SubscriptionService _subscriptionService;
    private readonly ImageProcessor _imageProcessor;
    // Only the parts of the storage the upload needs: saving new files, and deleting them again after a failure.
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

    // cancellationToken (the request being aborted) stops the work before the database transaction starts.
    // The transaction itself and the cleanup after a failure always run to the end.
    public async Task<PhotoUploadResult> UploadAsync(string userId, string author, PhotoUploadRequest request, CancellationToken cancellationToken = default)
    {
        var description = request.Description?.Trim() ?? "";
        var hashtags = PhotoMetadataRules.NormalizeHashtags(request.Hashtags);
        var outputFormat = request.Format?.Trim().ToUpperInvariant();

        // Only the first handler is called; it passes the request along the chain until one check fails.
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

        // Keys of the files THIS upload has saved, set only after SaveAsync succeeded. A failed upload deletes
        // exactly these, so a file that existed before (a key collision) is never deleted.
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

            // 1. Encode everything locally first: the image into a temporary file (large images do not fill the memory),
            //    the small thumbnail into memory. If the image is invalid, nothing has been saved to storage yet.
            //    The temporary file deletes itself when it is disposed at the end of this block, also after an error.
            await using var encodedImage = _tempFolder.CreateFile();

            await using (var stream = file.OpenReadStream())
            {
                (width, height) = await _imageProcessor.SaveAsync(stream, originalFormat, encodedImage, storedFormat, request.Width, request.Height);
            }

            storedFileSize = encodedImage.Length;

            // The thumbnail is made from the encoded image, which is already rotated and has no metadata.
            using var encodedThumbnail = new MemoryStream();
            encodedImage.Position = 0;
            await _imageProcessor.SaveThumbnailAsync(encodedImage, storedFormat, encodedThumbnail);

            // 2. Save both files. Each key is remembered only after its file was saved completely.
            cancellationToken.ThrowIfCancellationRequested();
            encodedImage.Position = 0;
            await _fileWriter.SaveAsync(imageKey, encodedImage, ImageProcessor.GetMimeType(storedFormat), cancellationToken);
            savedImageKey = imageKey;

            encodedThumbnail.Position = 0;
            await _fileWriter.SaveAsync(thumbnailKey, encodedThumbnail, ImageProcessor.GetMimeType(ImageProcessor.ThumbnailFormat), cancellationToken);
            savedThumbnailKey = thumbnailKey;

            // 3. The database part. From here on the request is not cancelled any more, exactly as before.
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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The client went away before the database part. Nothing was saved; the files are removed below.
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
                // The transaction was rolled back (or never started), so a package activation inside it did not happen.
                _subscriptionService.DiscardUncommittedActivations();

                // Thumbnail first: as long as the image exists, the photo's own name still explains the leftover.
                await DeleteSavedFileAsync(savedThumbnailKey);
                await DeleteSavedFileAsync(savedImageKey);
            }
        }
    }

    // Cleanup after a failed upload. It never uses the request's cancellation token (a cancelled request must still
    // clean up) and never throws, so it cannot hide the error that made the upload fail.
    // If storage is unavailable, the file stays as a logged leftover. It cannot be reached through the API,
    // because files are only served for photo rows, and this upload saved no row.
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

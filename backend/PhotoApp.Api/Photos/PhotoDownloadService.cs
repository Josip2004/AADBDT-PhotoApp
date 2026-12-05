using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Data;
using PhotoApp.Api.DTOs;

namespace PhotoApp.Api.Photos;

public class PhotoDownloadResult
{
    public int StatusCode { get; set; }

    public string? Error { get; set; }

    // The file content. The controller sends it and then closes it.
    public Stream? Content { get; set; }

    public string ContentType { get; set; } = "";

    public string FileName { get; set; } = "";
}

// Prepares photo downloads. It only reads the database and the stored files,
// so a download never changes the photo, creates a record or counts as an upload.
public class PhotoDownloadService
{
    private const int MaxFileNameLength = 100;

    private readonly AppDbContext _context;
    private readonly IPhotoFileReader _fileReader;
    private readonly ImageProcessor _imageProcessor;
    private readonly ILogger<PhotoDownloadService> _logger;

    public PhotoDownloadService(
        AppDbContext context,
        IPhotoFileReader fileReader,
        ImageProcessor imageProcessor,
        ILogger<PhotoDownloadService> logger)
    {
        _context = context;
        _fileReader = fileReader;
        _imageProcessor = imageProcessor;
        _logger = logger;
    }

    // Returns an error message, or null if the options are valid.
    public static string? Validate(PhotoDownloadRequest request)
    {
        if (!IsValidSideLength(request.Width) || !IsValidSideLength(request.Height))
        {
            return $"Width and height must be between 1 and {ImageProcessor.MaxSideLength}.";
        }

        var format = NormalizeFormat(request.Format);

        if (format is not null && !ImageProcessor.IsSupportedFormat(format))
        {
            return "Format must be JPG, PNG or BMP.";
        }

        return null;
    }

    // The stored file is sent exactly as it is saved, byte for byte.
    // A storage failure (not a missing file) is not caught here: it becomes the general 500 answer,
    // so an outage is never reported as "not found".
    public async Task<PhotoDownloadResult> GetOriginalAsync(int photoId, CancellationToken cancellationToken = default)
    {
        var photo = await FindStoredPhotoAsync(photoId);

        if (photo is null)
        {
            return Failed(StatusCodes.Status404NotFound, "Photo not found.");
        }

        var content = await OpenStoredFileAsync(photoId, photo.StoredFilePath, cancellationToken);

        if (content is null)
        {
            return Failed(StatusCodes.Status404NotFound, "The photo file was not found.");
        }

        return new PhotoDownloadResult
        {
            StatusCode = StatusCodes.Status200OK,
            Content = content,
            ContentType = ImageProcessor.GetMimeType(photo.StoredFormat),
            FileName = CreateFileName(photoId, photo.OriginalFileName, "", photo.StoredFormat)
        };
    }

    // Makes a changed copy in memory. The stored file is opened only for reading.
    // Call Validate first.
    public async Task<PhotoDownloadResult> GetProcessedAsync(int photoId, PhotoDownloadRequest request, CancellationToken cancellationToken = default)
    {
        var photo = await FindStoredPhotoAsync(photoId);

        if (photo is null)
        {
            return Failed(StatusCodes.Status404NotFound, "Photo not found.");
        }

        var outputFormat = NormalizeFormat(request.Format) ?? photo.StoredFormat;
        byte[] bytes;

        await using (var input = await OpenStoredFileAsync(photoId, photo.StoredFilePath, cancellationToken))
        {
            if (input is null)
            {
                return Failed(StatusCodes.Status404NotFound, "The photo file was not found.");
            }

            try
            {
                bytes = await _imageProcessor.ProcessAsync(input, photo.StoredFormat, outputFormat, BuildFilter(request));
            }
            catch (InvalidImageException)
            {
                _logger.LogError("Stored image of photo {PhotoId} is damaged or has the wrong format.", photoId);
                return Failed(StatusCodes.Status500InternalServerError, "The stored image could not be processed.");
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Processing photo {PhotoId} for download failed.", photoId);
                return Failed(StatusCodes.Status500InternalServerError, "The stored image could not be processed.");
            }
        }

        return new PhotoDownloadResult
        {
            StatusCode = StatusCodes.Status200OK,
            Content = new MemoryStream(bytes),
            ContentType = ImageProcessor.GetMimeType(outputFormat),
            FileName = CreateFileName(photoId, photo.OriginalFileName, "-processed", outputFormat)
        };
    }

    // Builds the chain with the Decorator pattern: resizing always runs first, then each chosen effect.
    // Resizing first also makes sepia and blur faster, because they work on fewer pixels.
    private static IImageFilter BuildFilter(PhotoDownloadRequest request)
    {
        IImageFilter filter = new ResizeFilter(request.Width, request.Height);

        if (request.Sepia == true)
        {
            filter = new SepiaFilter(filter);
        }

        if (request.Blur == true)
        {
            filter = new BlurFilter(filter);
        }

        return filter;
    }

    // Null if the file is missing. A stored key that breaks the rules (it could only have been written into the
    // database by hand) is treated as missing as well, exactly like the old path check, and logged.
    private async Task<Stream?> OpenStoredFileAsync(int photoId, string key, CancellationToken cancellationToken)
    {
        if (!PhotoFileNames.IsValidKey(key))
        {
            _logger.LogWarning("Photo {PhotoId} has an invalid storage key; its file is treated as missing.", photoId);
            return null;
        }

        return await _fileReader.OpenReadAsync(key, cancellationToken);
    }

    // Old text-only photos have no file, so they are treated as not found.
    private async Task<StoredPhoto?> FindStoredPhotoAsync(int photoId)
    {
        return await _context.Photos
            .AsNoTracking()
            .Where(p => p.Id == photoId && p.StoredFilePath != null && p.StoredFormat != null)
            .Select(p => new StoredPhoto(p.StoredFilePath!, p.StoredFormat!, p.OriginalFileName))
            .FirstOrDefaultAsync();
    }

    // The name is made only from safe characters, so it cannot contain paths, quotes or line breaks.
    // The extension always matches the downloaded format.
    private static string CreateFileName(int photoId, string? originalFileName, string suffix, string format)
    {
        var name = Path.GetFileNameWithoutExtension(originalFileName ?? "");
        name = new string(name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray()).Trim('_');

        if (name.Length == 0)
        {
            name = $"photo-{photoId}";
        }

        if (name.Length > MaxFileNameLength)
        {
            name = name[..MaxFileNameLength];
        }

        return $"{name}{suffix}.{format.ToLowerInvariant()}";
    }

    private static string? NormalizeFormat(string? format)
    {
        return format?.Trim().ToUpperInvariant();
    }

    private static bool IsValidSideLength(int? value)
    {
        return value is null || (value >= 1 && value <= ImageProcessor.MaxSideLength);
    }

    private static PhotoDownloadResult Failed(int statusCode, string error)
    {
        return new PhotoDownloadResult { StatusCode = statusCode, Error = error };
    }

    private record StoredPhoto(string StoredFilePath, string StoredFormat, string? OriginalFileName);
}

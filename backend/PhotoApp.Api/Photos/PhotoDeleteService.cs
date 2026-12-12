using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Data;

namespace PhotoApp.Api.Photos;

public class PhotoDeleteResult
{
    public int StatusCode { get; set; }

    public string? Error { get; set; }
}

public class PhotoDeleteService
{
    private readonly AppDbContext _context;
    private readonly IPhotoFileDeleter _fileDeleter;
    private readonly ILogger<PhotoDeleteService> _logger;

    public PhotoDeleteService(AppDbContext context, IPhotoFileDeleter fileDeleter, ILogger<PhotoDeleteService> logger)
    {
        _context = context;
        _fileDeleter = fileDeleter;
        _logger = logger;
    }

    public Task<PhotoDeleteResult> DeleteAsync(int photoId, string userId)
    {
        return DeletePhotoAsync(photoId, userId);
    }

    public Task<PhotoDeleteResult> DeleteAsAdminAsync(int photoId)
    {
        return DeletePhotoAsync(photoId, null);
    }

    private async Task<PhotoDeleteResult> DeletePhotoAsync(int photoId, string? requiredOwnerId)
    {
        string? storedFilePath;

        await using (var transaction = await _context.Database.BeginTransactionAsync())
        {
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT 1 FROM "Photos" WHERE "Id" = {photoId} FOR UPDATE""");

            var photo = await _context.Photos
                .Where(p => p.Id == photoId)
                .Select(p => new { p.OwnerId, p.StoredFilePath })
                .FirstOrDefaultAsync();

            if (photo is null)
            {
                return Failed(StatusCodes.Status404NotFound, "Photo not found.");
            }

            if (requiredOwnerId is not null && photo.OwnerId != requiredOwnerId)
            {
                return Failed(StatusCodes.Status403Forbidden, "You can delete only your own photos.");
            }

            storedFilePath = photo.StoredFilePath;

            await _context.PhotoHashtags.Where(link => link.PhotoId == photoId).ExecuteDeleteAsync();
            await _context.Photos.Where(p => p.Id == photoId).ExecuteDeleteAsync();

            await transaction.CommitAsync();
        }

        // Old text-only photos have no files.
        if (storedFilePath is not null)
        {
            await DeleteFilesAsync(photoId, storedFilePath);
        }

        return new PhotoDeleteResult { StatusCode = StatusCodes.Status204NoContent };
    }

    private async Task DeleteFilesAsync(int photoId, string storedFilePath)
    {
        if (await _context.Photos.AnyAsync(p => p.StoredFilePath == storedFilePath))
        {
            _logger.LogWarning("Files of deleted photo {PhotoId} are still used by another photo and were kept.", photoId);
            return;
        }

        if (!PhotoFileNames.IsValidKey(storedFilePath))
        {
            _logger.LogWarning("Deleted photo {PhotoId} had an invalid storage key; no file was deleted.", photoId);
            return;
        }

        await DeleteFileAsync(photoId, storedFilePath);
        await DeleteFileAsync(photoId, PhotoFileNames.ThumbnailKey(storedFilePath));
    }

    private async Task DeleteFileAsync(int photoId, string key)
    {
        try
        {
            await _fileDeleter.DeleteAsync(key, CancellationToken.None);
        }
        catch (PhotoStorageException exception)
        {
            _logger.LogWarning(exception, "A file of deleted photo {PhotoId} could not be deleted and was left in storage.", photoId);
        }
    }

    private static PhotoDeleteResult Failed(int statusCode, string error)
    {
        return new PhotoDeleteResult { StatusCode = statusCode, Error = error };
    }
}

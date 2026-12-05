using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Data;

namespace PhotoApp.Api.Photos;

public class PhotoDeleteResult
{
    public int StatusCode { get; set; }

    public string? Error { get; set; }
}

// Deletes a photo: its database row, its hashtag links and its stored files (image and thumbnail).
// Owners can delete only their own photos (DELETE /api/photos/{id}). Administrators can delete any photo,
// through the administrator's DeletePhotoCommand, which uses this same code. So the rules are written once.
//
// The database and the photo storage cannot share one transaction, so the order matters:
// 1. The photo row and its hashtag links are deleted in one database transaction.
//    If this fails, nothing is deleted, and the files are not touched.
// 2. Only after the commit are the files deleted. If that fails, the photo is still gone,
//    and the leftover files are logged. They cannot be reached through the API any more,
//    because files are only served by looking up a photo row.
//
// The upload history is not touched: deleting a photo frees space in the total photo limit (which counts the
// photos a user owns), but it does not give back today's upload (which counts the upload history).
// The storage is used only through IPhotoFileDeleter, so this works the same for local and S3 storage.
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

    // Used by DELETE /api/photos/{id}. Old text-only photos have no owner, so no user can delete them.
    public Task<PhotoDeleteResult> DeleteAsync(int photoId, string userId)
    {
        return DeletePhotoAsync(photoId, userId);
    }

    // Used only by the administrator's DeletePhotoCommand. There is no owner check.
    public Task<PhotoDeleteResult> DeleteAsAdminAsync(int photoId)
    {
        return DeletePhotoAsync(photoId, null);
    }

    // requiredOwnerId is null when an administrator deletes the photo.
    private async Task<PhotoDeleteResult> DeletePhotoAsync(int photoId, string? requiredOwnerId)
    {
        string? storedFilePath;

        await using (var transaction = await _context.Database.BeginTransactionAsync())
        {
            // Locks the photo row, so an edit of the same photo cannot add new hashtag links meanwhile.
            // If the owner and an administrator delete the same photo at the same time, the second one waits here
            // until the first has committed, then finds no photo and gets 404. The files are deleted only once.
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

            // The owner comes from the database and the user ID from the login token, never from the request body.
            if (requiredOwnerId is not null && photo.OwnerId != requiredOwnerId)
            {
                return Failed(StatusCodes.Status403Forbidden, "You can delete only your own photos.");
            }

            storedFilePath = photo.StoredFilePath;

            // Only this photo's links are removed. The hashtags stay, because other photos can use them.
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
        // Every upload gets a new random file name, so this should never be true.
        // It is checked anyway, so a file that another photo still uses is never deleted.
        if (await _context.Photos.AnyAsync(p => p.StoredFilePath == storedFilePath))
        {
            _logger.LogWarning("Files of deleted photo {PhotoId} are still used by another photo and were kept.", photoId);
            return;
        }

        // A key that breaks the storage rules could only have been written into the database by hand.
        // Nothing is deleted for it (the old path check also refused it); it is logged instead.
        if (!PhotoFileNames.IsValidKey(storedFilePath))
        {
            _logger.LogWarning("Deleted photo {PhotoId} had an invalid storage key; no file was deleted.", photoId);
            return;
        }

        await DeleteFileAsync(photoId, storedFilePath);
        await DeleteFileAsync(photoId, PhotoFileNames.ThumbnailKey(storedFilePath));
    }

    // A file that is already missing is not an error (the deleter does nothing).
    // The photo row is already gone, so this always runs to the end: no cancellation token is used.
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

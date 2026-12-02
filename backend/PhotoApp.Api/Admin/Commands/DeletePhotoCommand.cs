using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Data;
using PhotoApp.Api.Photos;

namespace PhotoApp.Api.Admin.Commands;

// Command pattern: a concrete command. Deletes one photo of any user.
// Receivers: the database (photo row and its hashtag links) and IPhotoFileDeleter (image and thumbnail).
//
// The database and the file system cannot share one transaction, so the order matters:
// 1. The photo row and its hashtag links are deleted in one database transaction.
//    If this fails, nothing is deleted, and the files are not touched.
// 2. Only after the commit are the files deleted. If that fails, the photo is still gone,
//    and the leftover files are logged. They cannot be reached through the API any more,
//    because files are only served by looking up a photo row.
public class DeletePhotoCommand : IAdminCommand
{
    private readonly int _photoId;
    private readonly AppDbContext _context;
    private readonly IPhotoFileDeleter _fileDeleter;
    private readonly ILogger<DeletePhotoCommand> _logger;

    public DeletePhotoCommand(int photoId, AppDbContext context, IPhotoFileDeleter fileDeleter, ILogger<DeletePhotoCommand> logger)
    {
        _photoId = photoId;
        _context = context;
        _fileDeleter = fileDeleter;
        _logger = logger;
    }

    public async Task<AdminCommandResult> ExecuteAsync()
    {
        string? storedFilePath;

        await using (var transaction = await _context.Database.BeginTransactionAsync())
        {
            // Locks the photo row, so an edit of the same photo cannot add new hashtag links meanwhile.
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT 1 FROM "Photos" WHERE "Id" = {_photoId} FOR UPDATE""");

            var photo = await _context.Photos
                .Where(p => p.Id == _photoId)
                .Select(p => new { p.StoredFilePath })
                .FirstOrDefaultAsync();

            if (photo is null)
            {
                return AdminCommandResult.Failed(StatusCodes.Status404NotFound, "Photo not found.");
            }

            storedFilePath = photo.StoredFilePath;

            // Only this photo's links are removed. The hashtags stay, because other photos can use them.
            await _context.PhotoHashtags.Where(link => link.PhotoId == _photoId).ExecuteDeleteAsync();
            await _context.Photos.Where(p => p.Id == _photoId).ExecuteDeleteAsync();

            await transaction.CommitAsync();
        }

        // Old text-only photos have no files.
        if (storedFilePath is not null)
        {
            await DeleteFilesAsync(storedFilePath);
        }

        return AdminCommandResult.Success();
    }

    private async Task DeleteFilesAsync(string storedFilePath)
    {
        // Every upload gets a new random file name, so this should never be true.
        // It is checked anyway, so a file that another photo still uses is never deleted.
        if (await _context.Photos.AnyAsync(p => p.StoredFilePath == storedFilePath))
        {
            _logger.LogWarning("Files of deleted photo {PhotoId} are still used by another photo and were kept.", _photoId);
            return;
        }

        DeleteFile(storedFilePath);
        DeleteFile(PhotoStorage.GetThumbnailRelativePath(storedFilePath));
    }

    // A file that is already missing is not an error.
    private void DeleteFile(string relativePath)
    {
        try
        {
            _fileDeleter.Delete(relativePath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "A file of deleted photo {PhotoId} could not be deleted and was left in storage.", _photoId);
        }
    }
}

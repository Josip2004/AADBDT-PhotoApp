using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Data;
using PhotoApp.Api.DTOs;

namespace PhotoApp.Api.Photos;

public class PhotoEditResult
{
    public int StatusCode { get; set; }

    public string? Error { get; set; }
}

// Lets the owner of a photo change its description and hashtags, and nothing else.
public class PhotoEditService
{
    private readonly AppDbContext _context;
    private readonly HashtagService _hashtagService;

    public PhotoEditService(AppDbContext context, HashtagService hashtagService)
    {
        _context = context;
        _hashtagService = hashtagService;
    }

    public async Task<PhotoEditResult> EditAsync(int photoId, string userId, PhotoEditRequest request)
    {
        var photo = await _context.Photos
            .Where(p => p.Id == photoId)
            .Select(p => new { p.OwnerId })
            .FirstOrDefaultAsync();

        if (photo is null)
        {
            return Failed(StatusCodes.Status404NotFound, "Photo not found.");
        }

        // Old text-only photos have no owner, so nobody can edit them.
        if (photo.OwnerId != userId)
        {
            return Failed(StatusCodes.Status403Forbidden, "You can edit only your own photos.");
        }

        var description = request.Description?.Trim() ?? "";
        var hashtags = PhotoMetadataRules.NormalizeHashtags(request.Hashtags);

        // A missing list is an error, so a forgotten field cannot delete all hashtags by accident.
        // Sending an empty list removes them on purpose.
        var validationError = request.Hashtags is null
            ? "Hashtags are required. Send an empty list to remove them."
            : PhotoMetadataRules.ValidateDescription(description) ?? PhotoMetadataRules.ValidateHashtags(hashtags);

        if (validationError is not null)
        {
            return Failed(StatusCodes.Status400BadRequest, validationError);
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();

        // This update writes only the description and locks the photo row,
        // so simultaneous edits of one photo run one after the other.
        var updatedRows = await _context.Photos
            .Where(p => p.Id == photoId && p.OwnerId == userId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.Description, description));

        if (updatedRows == 0)
        {
            return Failed(StatusCodes.Status404NotFound, "Photo not found.");
        }

        await _hashtagService.ReplaceOnPhotoAsync(photoId, hashtags);

        await transaction.CommitAsync();

        return new PhotoEditResult { StatusCode = StatusCodes.Status200OK };
    }

    private static PhotoEditResult Failed(int statusCode, string error)
    {
        return new PhotoEditResult { StatusCode = statusCode, Error = error };
    }
}

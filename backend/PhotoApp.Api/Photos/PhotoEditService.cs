using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Data;
using PhotoApp.Api.DTOs;

namespace PhotoApp.Api.Photos;

public class PhotoEditResult
{
    public int StatusCode { get; set; }

    public string? Error { get; set; }
}

// Changes the description and hashtags of a photo, and nothing else.
// Owners can edit only their own photos. Administrators can edit any photo.
public class PhotoEditService
{
    private readonly AppDbContext _context;
    private readonly HashtagService _hashtagService;

    public PhotoEditService(AppDbContext context, HashtagService hashtagService)
    {
        _context = context;
        _hashtagService = hashtagService;
    }

    // Used by PUT /api/photos/{id}. Old text-only photos have no owner, so no user can edit them.
    public Task<PhotoEditResult> EditAsync(int photoId, string userId, PhotoEditRequest request)
    {
        return EditPhotoAsync(photoId, userId, request);
    }

    // Used only by the administrator's EditPhotoCommand. There is no owner check,
    // so old text-only photos can be edited too. The validation rules are the same.
    public Task<PhotoEditResult> EditAsAdminAsync(int photoId, PhotoEditRequest request)
    {
        return EditPhotoAsync(photoId, null, request);
    }

    // requiredOwnerId is null when an administrator edits the photo.
    private async Task<PhotoEditResult> EditPhotoAsync(int photoId, string? requiredOwnerId, PhotoEditRequest request)
    {
        var photo = await _context.Photos
            .Where(p => p.Id == photoId)
            .Select(p => new { p.OwnerId })
            .FirstOrDefaultAsync();

        if (photo is null)
        {
            return Failed(StatusCodes.Status404NotFound, "Photo not found.");
        }

        if (requiredOwnerId is not null && photo.OwnerId != requiredOwnerId)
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
            .Where(p => p.Id == photoId && (requiredOwnerId == null || p.OwnerId == requiredOwnerId))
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

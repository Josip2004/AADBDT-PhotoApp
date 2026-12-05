using PhotoApp.Api.Photos;

namespace PhotoApp.Api.Admin.Commands;

// Command pattern: a concrete command. Deletes one photo of any user.
// Receiver: PhotoDeleteService, the same code that owners use (DELETE /api/photos/{id}), so the database-first
// order, the protection of shared files and the handling of storage failures are the same for both.
public class DeletePhotoCommand : IAdminCommand
{
    private readonly int _photoId;
    private readonly PhotoDeleteService _photoDeleteService;

    public DeletePhotoCommand(int photoId, PhotoDeleteService photoDeleteService)
    {
        _photoId = photoId;
        _photoDeleteService = photoDeleteService;
    }

    public async Task<AdminCommandResult> ExecuteAsync()
    {
        var result = await _photoDeleteService.DeleteAsAdminAsync(_photoId);

        return result.Error is null
            ? AdminCommandResult.Success()
            : AdminCommandResult.Failed(result.StatusCode, result.Error);
    }
}

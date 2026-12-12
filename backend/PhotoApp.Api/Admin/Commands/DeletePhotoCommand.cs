using PhotoApp.Api.Photos;

namespace PhotoApp.Api.Admin.Commands;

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

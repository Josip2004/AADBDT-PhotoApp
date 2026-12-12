using PhotoApp.Api.DTOs;
using PhotoApp.Api.Photos;

namespace PhotoApp.Api.Admin.Commands;

public class EditPhotoCommand : IAdminCommand
{
    private readonly int _photoId;
    private readonly PhotoEditRequest _request;
    private readonly PhotoEditService _photoEditService;

    public EditPhotoCommand(int photoId, PhotoEditRequest request, PhotoEditService photoEditService)
    {
        _photoId = photoId;
        _request = request;
        _photoEditService = photoEditService;
    }

    public async Task<AdminCommandResult> ExecuteAsync()
    {
        var result = await _photoEditService.EditAsAdminAsync(_photoId, _request);

        return result.Error is null
            ? AdminCommandResult.Success()
            : AdminCommandResult.Failed(result.StatusCode, result.Error);
    }
}

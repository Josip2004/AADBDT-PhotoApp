using PhotoApp.Api.DTOs;
using PhotoApp.Api.Photos;

namespace PhotoApp.Api.Admin.Commands;

// Command pattern: a concrete command. Changes the description and hashtags of any photo.
// Receiver: PhotoEditService, the same code that owners use, so the validation rules are the same.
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

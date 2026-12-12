using PhotoApp.Api.DTOs;

namespace PhotoApp.Api.Photos;

public abstract class UploadValidationHandler
{
    private UploadValidationHandler? _next;

    public UploadValidationHandler SetNext(UploadValidationHandler next)
    {
        _next = next;
        return next;
    }

    public string? Handle(PhotoUploadRequest request)
    {
        var error = Check(request);

        if (error is not null)
        {
            return error;
        }

        return _next?.Handle(request);
    }

    protected abstract string? Check(PhotoUploadRequest request);
}

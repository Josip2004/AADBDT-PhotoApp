using PhotoApp.Api.DTOs;

namespace PhotoApp.Api.Photos;

// Chain of Responsibility: one link in the chain of upload request checks.
// Each handler checks one rule. If the rule fails, the chain stops with that error message;
// otherwise the request is passed on to the next handler. The end of the chain means "valid".
public abstract class UploadValidationHandler
{
    private UploadValidationHandler? _next;

    // Connects the next handler and returns it, so a chain can be written as a.SetNext(b).SetNext(c).
    public UploadValidationHandler SetNext(UploadValidationHandler next)
    {
        _next = next;
        return next;
    }

    // Returns the first error message in the chain, or null when every handler accepted the request.
    public string? Handle(PhotoUploadRequest request)
    {
        var error = Check(request);

        if (error is not null)
        {
            return error;
        }

        return _next?.Handle(request);
    }

    // The rule of this handler: an error message, or null when the request is fine for this rule.
    protected abstract string? Check(PhotoUploadRequest request);
}

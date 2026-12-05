using PhotoApp.Api.DTOs;

namespace PhotoApp.Api.Photos;

// The order of the checks decides which message the user sees when several things are wrong.
// A new rule is a new handler added here; PhotoUploadService does not change.
public static class UploadValidationChain
{
    public static UploadValidationHandler Create()
    {
        var first = new FileRequiredHandler();

        first.SetNext(new DescriptionAndHashtagsHandler())
            .SetNext(new ResizeValuesHandler())
            .SetNext(new OutputFormatHandler());

        return first;
    }
}

public class FileRequiredHandler : UploadValidationHandler
{
    protected override string? Check(PhotoUploadRequest request)
    {
        if (request.File is null || request.File.Length == 0)
        {
            return "Please choose an image file.";
        }

        return null;
    }
}

public class DescriptionAndHashtagsHandler : UploadValidationHandler
{
    protected override string? Check(PhotoUploadRequest request)
    {
        var description = request.Description?.Trim() ?? "";
        var hashtags = PhotoMetadataRules.NormalizeHashtags(request.Hashtags);

        return PhotoMetadataRules.ValidateDescription(description) ?? PhotoMetadataRules.ValidateHashtags(hashtags);
    }
}

public class ResizeValuesHandler : UploadValidationHandler
{
    protected override string? Check(PhotoUploadRequest request)
    {
        if (!IsValid(request.Width) || !IsValid(request.Height))
        {
            return $"Resize width and height must be between 1 and {ImageProcessor.MaxSideLength}.";
        }

        return null;
    }

    // No value means "keep the original size".
    private static bool IsValid(int? value)
    {
        return value is null || (value >= 1 && value <= ImageProcessor.MaxSideLength);
    }
}

public class OutputFormatHandler : UploadValidationHandler
{
    protected override string? Check(PhotoUploadRequest request)
    {
        // No format means "keep the original format".
        var outputFormat = request.Format?.Trim().ToUpperInvariant();

        if (outputFormat is not null && !ImageProcessor.IsSupportedFormat(outputFormat))
        {
            return "Output format must be JPG, PNG or BMP.";
        }

        return null;
    }
}

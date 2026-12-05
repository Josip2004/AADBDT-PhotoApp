namespace PhotoApp.Api.Subscription;

// Strategy pattern: the strategy interface. Each package decides for itself whether an upload is allowed.
// SubscriptionService (the context) only counts the usage in the database and asks the user's package.
// Each Check method returns an error message for the user, or null when the package allows the upload.
public interface ISubscriptionStrategy
{
    string PackageName { get; }

    // Decimal megabytes: 1 MB = 1,000,000 bytes.
    long MaxPhotoSizeBytes { get; }

    int MaxUploadsPerDay { get; }

    int MaxTotalPhotos { get; }

    string? CheckFileSize(long fileSizeBytes);

    // uploadsToday: uploads recorded since 00:00 UTC today, before this upload.
    string? CheckUploadsToday(int uploadsToday);

    // totalPhotos: photos the user owns, before this upload.
    string? CheckTotalPhotos(int totalPhotos);
}

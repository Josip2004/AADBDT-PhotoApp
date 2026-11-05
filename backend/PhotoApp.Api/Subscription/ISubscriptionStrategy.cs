namespace PhotoApp.Api.Subscription;

public interface ISubscriptionStrategy
{
    string PackageName { get; }

    // Decimal megabytes: 1 MB = 1,000,000 bytes.
    long MaxPhotoSizeBytes { get; }

    int MaxUploadsPerDay { get; }

    int MaxTotalPhotos { get; }
}

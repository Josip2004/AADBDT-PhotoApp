namespace PhotoApp.Api.Subscription;

public interface ISubscriptionStrategy
{
    string PackageName { get; }

    long MaxPhotoSizeBytes { get; }

    int MaxUploadsPerDay { get; }

    int MaxTotalPhotos { get; }

    string? CheckFileSize(long fileSizeBytes);

    string? CheckUploadsToday(int uploadsToday);

    string? CheckTotalPhotos(int totalPhotos);
}

namespace PhotoApp.Api.Subscription;

public abstract class SubscriptionStrategy : ISubscriptionStrategy
{
    public abstract string PackageName { get; }

    public abstract long MaxPhotoSizeBytes { get; }

    public abstract int MaxUploadsPerDay { get; }

    public abstract int MaxTotalPhotos { get; }

    public string? CheckFileSize(long fileSizeBytes)
    {
        if (fileSizeBytes > MaxPhotoSizeBytes)
        {
            return $"The file is too large. Your {PackageName} package allows up to {MaxPhotoSizeBytes / 1_000_000} MB per photo.";
        }

        return null;
    }

    public string? CheckUploadsToday(int uploadsToday)
    {
        if (uploadsToday >= MaxUploadsPerDay)
        {
            return $"Your {PackageName} package allows {MaxUploadsPerDay} uploads per day. Please try again after 00:00 UTC.";
        }

        return null;
    }

    public string? CheckTotalPhotos(int totalPhotos)
    {
        if (totalPhotos >= MaxTotalPhotos)
        {
            return $"Your {PackageName} package allows {MaxTotalPhotos} photos in total.";
        }

        return null;
    }
}

namespace PhotoApp.Api.Subscription;

public class ProStrategy : ISubscriptionStrategy
{
    public string PackageName => "PRO";

    public long MaxPhotoSizeBytes => 15_000_000;

    public int MaxUploadsPerDay => 10;

    public int MaxTotalPhotos => 100;
}

namespace PhotoApp.Api.Subscription;

public class GoldStrategy : ISubscriptionStrategy
{
    public string PackageName => "GOLD";

    public long MaxPhotoSizeBytes => 30_000_000;

    public int MaxUploadsPerDay => 30;

    public int MaxTotalPhotos => 500;
}

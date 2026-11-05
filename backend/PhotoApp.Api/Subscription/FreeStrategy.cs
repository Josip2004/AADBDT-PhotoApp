namespace PhotoApp.Api.Subscription;

public class FreeStrategy : ISubscriptionStrategy
{
    public string PackageName => "FREE";

    public long MaxPhotoSizeBytes => 5_000_000;

    public int MaxUploadsPerDay => 3;

    public int MaxTotalPhotos => 20;
}

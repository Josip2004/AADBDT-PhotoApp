namespace PhotoApp.Api.Subscription;

public class FreeStrategy : SubscriptionStrategy
{
    public override string PackageName => "FREE";

    public override long MaxPhotoSizeBytes => 5_000_000;

    public override int MaxUploadsPerDay => 3;

    public override int MaxTotalPhotos => 20;
}

namespace PhotoApp.Api.Subscription;

public class GoldStrategy : SubscriptionStrategy
{
    public override string PackageName => "GOLD";

    public override long MaxPhotoSizeBytes => 30_000_000;

    public override int MaxUploadsPerDay => 30;

    public override int MaxTotalPhotos => 500;
}

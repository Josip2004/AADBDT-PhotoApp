namespace PhotoApp.Api.Subscription;

public class ProStrategy : SubscriptionStrategy
{
    public override string PackageName => "PRO";

    public override long MaxPhotoSizeBytes => 15_000_000;

    public override int MaxUploadsPerDay => 10;

    public override int MaxTotalPhotos => 100;
}

namespace PhotoApp.Api.Subscription;

public class QuotaUsage
{
    public required ISubscriptionStrategy Package { get; init; }

    public int UploadsToday { get; init; }

    public int OwnedPhotos { get; init; }

    public int RemainingUploadsToday { get; init; }

    public int RemainingTotalPhotos { get; init; }
}

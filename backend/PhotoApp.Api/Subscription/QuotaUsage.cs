namespace PhotoApp.Api.Subscription;

// The result of SubscriptionService.GetQuotaUsageAsync: the package limits and how much is used.
// The limits come from the package's strategy, so they are never written down a second time.
public class QuotaUsage
{
    public required ISubscriptionStrategy Package { get; init; }

    // Uploads recorded in the upload history since 00:00 UTC today. Deleted photos still count.
    public int UploadsToday { get; init; }

    // Photos the user owns right now (photos with an OwnerId, which only real uploads have).
    public int OwnedPhotos { get; init; }

    public int RemainingUploadsToday { get; init; }

    public int RemainingTotalPhotos { get; init; }
}

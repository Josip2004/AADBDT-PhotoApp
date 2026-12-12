namespace PhotoApp.Api.DTOs;

public class AdminUserStatisticsResponse
{
    public string UserId { get; set; } = "";

    public string Email { get; set; } = "";

    public List<string> Roles { get; set; } = new();

    public string EffectivePackage { get; set; } = "";

    public string? PendingPackage { get; set; }

    public DateTime? PendingPackageEffectiveAtUtc { get; set; }

    public AdminUserPhotoStatistics Photos { get; set; } = new();

    public AdminUserQuotaStatistics Subscription { get; set; } = new();

    public AdminUserActivityStatistics Activity { get; set; } = new();
}

public class AdminUserPhotoStatistics
{
    public int OwnedPhotos { get; set; }

    public int OwnedPhotosWithImageFiles { get; set; }

    public int RecordedUploadsTotal { get; set; }

    public int RecordedUploadsToday { get; set; }
}

public class AdminUserQuotaStatistics
{
    public long MaxPhotoSizeBytes { get; set; }

    public int MaxUploadsPerDay { get; set; }

    public int MaxTotalPhotos { get; set; }

    public int RemainingUploadsToday { get; set; }

    public int RemainingTotalPhotos { get; set; }
}

public class AdminUserActivityStatistics
{
    public int RecordedActivities { get; set; }

    public int SuccessfulActivities { get; set; }

    public int FailedActivities { get; set; }

    public int SuccessfulOriginalDownloads { get; set; }

    public int SuccessfulProcessedDownloads { get; set; }

    public int SuccessfulSearches { get; set; }

    public int SuccessfulPhotoEdits { get; set; }

    public DateTime? LastActivityAtUtc { get; set; }
}

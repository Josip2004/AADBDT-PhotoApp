namespace PhotoApp.Api.DTOs;

// Statistics about one user, for administrators.
// Only these fields are returned. Password hashes, security stamps, tokens and other
// Identity values are never selected from the database.
//
// "Recorded" means "found in the stored records". Upload history only covers uploads of photos
// that still existed when it was introduced, plus every upload since. The activity log only covers
// requests made since logging was introduced. Neither is a complete lifetime total.
public class AdminUserStatisticsResponse
{
    public string UserId { get; set; } = "";

    public string Email { get; set; } = "";

    public List<string> Roles { get; set; } = new();

    // The package the user has right now. A pending package whose date has passed counts as active.
    public string EffectivePackage { get; set; } = "";

    public string? PendingPackage { get; set; }

    public DateTime? PendingPackageEffectiveAtUtc { get; set; }

    public AdminUserPhotoStatistics Photos { get; set; } = new();

    public AdminUserQuotaStatistics Subscription { get; set; } = new();

    public AdminUserActivityStatistics Activity { get; set; } = new();
}

public class AdminUserPhotoStatistics
{
    // Photos the user owns now. Deleted photos are not included.
    public int OwnedPhotos { get; set; }

    // Owned photos that have a stored image file.
    public int OwnedPhotosWithImageFiles { get; set; }

    // Rows in the upload history, including uploads whose photo was deleted later.
    public int RecordedUploadsTotal { get; set; }

    // Rows in the upload history since 00:00 UTC today.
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

// Only actions the user did themselves. An administrator's action on this user's account
// is recorded under the administrator and is not counted here.
public class AdminUserActivityStatistics
{
    public int RecordedActivities { get; set; }

    public int SuccessfulActivities { get; set; }

    public int FailedActivities { get; set; }

    public int SuccessfulOriginalDownloads { get; set; }

    public int SuccessfulProcessedDownloads { get; set; }

    public int SuccessfulSearches { get; set; }

    // Edits made through the normal photo edit endpoint (photo.edit).
    public int SuccessfulPhotoEdits { get; set; }

    // Null if nothing has been recorded for this user.
    public DateTime? LastActivityAtUtc { get; set; }
}

namespace PhotoApp.Api.DTOs;

public class SubscriptionResponse
{
    public string CurrentPackage { get; set; } = "";

    public long MaxPhotoSizeBytes { get; set; }

    public long MaxPhotoSizeMb { get; set; }

    public int MaxUploadsPerDay { get; set; }

    public int MaxTotalPhotos { get; set; }

    public int PhotosUploadedToday { get; set; }

    public int TotalPhotosUploaded { get; set; }

    public int RemainingUploadsToday { get; set; }

    public int RemainingTotalPhotos { get; set; }

    public string? PendingPackage { get; set; }

    public DateTime? PendingPackageEffectiveAtUtc { get; set; }

    public bool CanRequestChangeToday { get; set; }
}

using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Data;
using PhotoApp.Api.DTOs;

namespace PhotoApp.Api.Subscription;

public class SubscriptionService
{
    private readonly AppDbContext _context;
    private readonly IEnumerable<ISubscriptionStrategy> _strategies;

    // The strategies come from Program.cs, so adding a package does not change this class.
    public SubscriptionService(AppDbContext context, IEnumerable<ISubscriptionStrategy> strategies)
    {
        _context = context;
        _strategies = strategies;
    }

    public bool IsValidPackage(string package)
    {
        return _strategies.Any(strategy => strategy.PackageName == package);
    }

    public async Task<SubscriptionResponse?> GetSubscriptionAsync(string userId)
    {
        var now = DateTime.UtcNow;
        var today = now.Date;

        await ActivatePendingPackageAsync(userId, now);

        var user = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);

        if (user is null)
        {
            return null;
        }

        var strategy = _strategies.First(s => s.PackageName == user.CurrentPackage);

        // Only real uploads set OwnerId and UploadedAtUtc, so old text-only photos are not counted.
        var totalPhotos = await _context.Photos.CountAsync(p => p.OwnerId == userId);
        var photosToday = await _context.Photos.CountAsync(p => p.OwnerId == userId && p.UploadedAtUtc >= today);

        return new SubscriptionResponse
        {
            CurrentPackage = strategy.PackageName,
            MaxPhotoSizeBytes = strategy.MaxPhotoSizeBytes,
            MaxPhotoSizeMb = strategy.MaxPhotoSizeBytes / 1_000_000,
            MaxUploadsPerDay = strategy.MaxUploadsPerDay,
            MaxTotalPhotos = strategy.MaxTotalPhotos,
            PhotosUploadedToday = photosToday,
            TotalPhotosUploaded = totalPhotos,
            RemainingUploadsToday = Math.Max(0, strategy.MaxUploadsPerDay - photosToday),
            RemainingTotalPhotos = Math.Max(0, strategy.MaxTotalPhotos - totalPhotos),
            PendingPackage = user.PendingPackage,
            PendingPackageEffectiveAtUtc = user.PendingPackageEffectiveAtUtc,
            CanRequestChangeToday = user.LastPackageChangeRequestAtUtc is null || user.LastPackageChangeRequestAtUtc < today
        };
    }

    // Locks the user's row until the current database transaction ends.
    public async Task LockUserAsync(string userId)
    {
        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"""SELECT 1 FROM "AspNetUsers" WHERE "Id" = {userId} FOR UPDATE""");
    }

    // Returns an error message, or null if the active package allows this upload.
    public async Task<string?> CheckUploadLimitsAsync(string userId, long fileSizeBytes)
    {
        var now = DateTime.UtcNow;
        var today = now.Date;

        await ActivatePendingPackageAsync(userId, now);

        var user = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);

        if (user is null)
        {
            return "User not found.";
        }

        var strategy = _strategies.First(s => s.PackageName == user.CurrentPackage);

        if (fileSizeBytes > strategy.MaxPhotoSizeBytes)
        {
            return $"The file is too large. Your {strategy.PackageName} package allows up to {strategy.MaxPhotoSizeBytes / 1_000_000} MB per photo.";
        }

        var photosToday = await _context.Photos.CountAsync(p => p.OwnerId == userId && p.UploadedAtUtc >= today);

        if (photosToday >= strategy.MaxUploadsPerDay)
        {
            return $"Your {strategy.PackageName} package allows {strategy.MaxUploadsPerDay} uploads per day. Please try again after 00:00 UTC.";
        }

        var totalPhotos = await _context.Photos.CountAsync(p => p.OwnerId == userId);

        if (totalPhotos >= strategy.MaxTotalPhotos)
        {
            return $"Your {strategy.PackageName} package allows {strategy.MaxTotalPhotos} photos in total.";
        }

        return null;
    }

    // Returns an error message, or null if the change was scheduled.
    public async Task<string?> RequestChangeAsync(string userId, string package)
    {
        if (!IsValidPackage(package))
        {
            return "Unknown package.";
        }

        var now = DateTime.UtcNow;
        var today = now.Date;

        await ActivatePendingPackageAsync(userId, now);

        var user = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);

        if (user is null)
        {
            return "User not found.";
        }

        if (user.CurrentPackage == package)
        {
            return "This package is already active.";
        }

        // The date check and the update are one SQL statement, so PostgreSQL
        // lets only one of several simultaneous requests change the row.
        var updatedRows = await _context.Users
            .Where(u => u.Id == userId
                && (u.LastPackageChangeRequestAtUtc == null || u.LastPackageChangeRequestAtUtc < today))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(u => u.PendingPackage, package)
                .SetProperty(u => u.PendingPackageEffectiveAtUtc, today.AddDays(1))
                .SetProperty(u => u.LastPackageChangeRequestAtUtc, now));

        return updatedRows == 0 ? "You can request only one package change per day." : null;
    }

    private async Task ActivatePendingPackageAsync(string userId, DateTime now)
    {
        await _context.Users
            .Where(u => u.Id == userId && u.PendingPackage != null && u.PendingPackageEffectiveAtUtc <= now)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(u => u.CurrentPackage, u => u.PendingPackage!)
                .SetProperty(u => u.PendingPackage, (string?)null)
                .SetProperty(u => u.PendingPackageEffectiveAtUtc, (DateTime?)null));
    }
}

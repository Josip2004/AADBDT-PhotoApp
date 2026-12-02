using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Activity;
using PhotoApp.Api.Data;
using PhotoApp.Api.DTOs;

namespace PhotoApp.Api.Subscription;

public class SubscriptionService
{
    private readonly AppDbContext _context;
    private readonly IEnumerable<ISubscriptionStrategy> _strategies;
    private readonly ActivityPublisher _activityPublisher;

    // Package activations made inside a transaction that has not committed yet.
    // This service is scoped, so the list belongs to one request.
    private readonly List<ActivityEvent> _activationsAwaitingCommit = new();

    // The strategies come from Program.cs, so adding a package does not change this class.
    public SubscriptionService(AppDbContext context, IEnumerable<ISubscriptionStrategy> strategies, ActivityPublisher activityPublisher)
    {
        _context = context;
        _strategies = strategies;
        _activityPublisher = activityPublisher;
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

        var quota = await GetQuotaUsageAsync(userId, user.CurrentPackage, today);
        var strategy = quota.Package;

        return new SubscriptionResponse
        {
            CurrentPackage = strategy.PackageName,
            MaxPhotoSizeBytes = strategy.MaxPhotoSizeBytes,
            MaxPhotoSizeMb = strategy.MaxPhotoSizeBytes / 1_000_000,
            MaxUploadsPerDay = strategy.MaxUploadsPerDay,
            MaxTotalPhotos = strategy.MaxTotalPhotos,
            PhotosUploadedToday = quota.UploadsToday,
            TotalPhotosUploaded = quota.OwnedPhotos,
            RemainingUploadsToday = quota.RemainingUploadsToday,
            RemainingTotalPhotos = quota.RemainingTotalPhotos,
            PendingPackage = user.PendingPackage,
            PendingPackageEffectiveAtUtc = user.PendingPackageEffectiveAtUtc,
            CanRequestChangeToday = user.LastPackageChangeRequestAtUtc is null || user.LastPackageChangeRequestAtUtc < today
        };
    }

    // Read-only: how much of the given package the user has used, and what is left.
    // It never activates a pending package, so administrators can call it without changing anything.
    // The caller decides which package is active. "today" is 00:00 UTC of the current day.
    public async Task<QuotaUsage> GetQuotaUsageAsync(string userId, string package, DateTime today)
    {
        var strategy = _strategies.First(s => s.PackageName == package);

        // Only real uploads set OwnerId, so old text-only photos are not counted.
        var ownedPhotos = await _context.Photos.CountAsync(p => p.OwnerId == userId);
        var uploadsToday = await CountUploadsSinceAsync(userId, today);

        return new QuotaUsage
        {
            Package = strategy,
            UploadsToday = uploadsToday,
            OwnedPhotos = ownedPhotos,
            // Never below zero: after a downgrade a user can own more photos than the new package allows.
            RemainingUploadsToday = Math.Max(0, strategy.MaxUploadsPerDay - uploadsToday),
            RemainingTotalPhotos = Math.Max(0, strategy.MaxTotalPhotos - ownedPhotos)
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

        var photosToday = await CountUploadsSinceAsync(userId, today);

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

        // The checks and the update are one SQL statement, so PostgreSQL
        // lets only one of several simultaneous requests change the row.
        // The package is checked again here, because an administrator may have
        // given the user this package after it was read above.
        var updatedRows = await _context.Users
            .Where(u => u.Id == userId
                && u.CurrentPackage != package
                && (u.LastPackageChangeRequestAtUtc == null || u.LastPackageChangeRequestAtUtc < today))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(u => u.PendingPackage, package)
                .SetProperty(u => u.PendingPackageEffectiveAtUtc, today.AddDays(1))
                .SetProperty(u => u.LastPackageChangeRequestAtUtc, now));

        if (updatedRows > 0)
        {
            return null;
        }

        var isAlreadyActive = await _context.Users.AnyAsync(u => u.Id == userId && u.CurrentPackage == package);

        return isAlreadyActive ? "This package is already active." : "You can request only one package change per day.";
    }

    // Used by administrators. The package is active at once and any pending change is cleared,
    // so the user is never left with an old request that would replace it the next day.
    // The once-per-day date is not changed, and photos and upload history are not touched.
    // Returns false if the user does not exist. Call IsValidPackage first.
    public async Task<bool> SetPackageNowAsync(string userId, string package)
    {
        // One SQL statement, so it cannot mix with a user's own request or an upload of the same user.
        // PostgreSQL runs updates of one row one after the other.
        var updatedRows = await _context.Users
            .Where(u => u.Id == userId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(u => u.CurrentPackage, package)
                .SetProperty(u => u.PendingPackage, (string?)null)
                .SetProperty(u => u.PendingPackageEffectiveAtUtc, (DateTime?)null));

        return updatedRows > 0;
    }

    // Daily usage comes from the upload history, which keeps a record even after the photo is deleted.
    // "since" is 00:00 UTC of the current day, the same day boundary as before.
    private async Task<int> CountUploadsSinceAsync(string userId, DateTime since)
    {
        return await _context.UploadHistories.CountAsync(h => h.UserId == userId && h.UploadedAtUtc >= since);
    }

    private async Task ActivatePendingPackageAsync(string userId, DateTime now)
    {
        var activatedRows = await _context.Users
            .Where(u => u.Id == userId && u.PendingPackage != null && u.PendingPackageEffectiveAtUtc <= now)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(u => u.CurrentPackage, u => u.PendingPackage!)
                .SetProperty(u => u.PendingPackage, (string?)null)
                .SetProperty(u => u.PendingPackageEffectiveAtUtc, (DateTime?)null));

        if (activatedRows == 0)
        {
            return;
        }

        // The update above changes the row only once, so there is only one event per activation.
        // It is not an HTTP action, so it is reported as an event of the application itself.
        var package = await _context.Users.Where(u => u.Id == userId).Select(u => u.CurrentPackage).FirstAsync();

        var activity = new ActivityEvent
        {
            UserId = null,
            ActorRole = ActorRoles.System,
            Action = ActivityActions.SubscriptionPackageActivated,
            IsSuccessful = true,
            StatusCode = StatusCodes.Status200OK,
            TargetType = ActivityTargets.User,
            TargetId = userId,
            Details = $"Scheduled package {package} became active."
        };

        if (_context.Database.CurrentTransaction is null)
        {
            // No transaction: PostgreSQL has already committed the update, so the activation is real.
            await _activityPublisher.PublishAsync(activity);
        }
        else
        {
            // Inside a transaction (an upload) the activation is real only if that transaction commits.
            // The caller publishes it after the commit, or discards it after a rollback.
            _activationsAwaitingCommit.Add(activity);
        }
    }

    // Call right after the caller's transaction has committed.
    // The list is emptied first, so calling this twice can never publish an event twice.
    public async Task PublishCommittedActivationsAsync()
    {
        var activities = _activationsAwaitingCommit.ToList();
        _activationsAwaitingCommit.Clear();

        foreach (var activity in activities)
        {
            await _activityPublisher.PublishAsync(activity);
        }
    }

    // Call when the caller's transaction did not commit. The package change was rolled back,
    // so it is not reported. The next request activates the package again and reports it then.
    public void DiscardUncommittedActivations()
    {
        _activationsAwaitingCommit.Clear();
    }
}

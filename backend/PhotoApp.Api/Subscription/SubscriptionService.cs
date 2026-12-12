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

    private readonly List<ActivityEvent> _activationsAwaitingCommit = new();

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

    public async Task<QuotaUsage> GetQuotaUsageAsync(string userId, string package, DateTime today)
    {
        var strategy = _strategies.First(s => s.PackageName == package);

        var ownedPhotos = await _context.Photos.CountAsync(p => p.OwnerId == userId);
        var uploadsToday = await CountUploadsSinceAsync(userId, today);

        return new QuotaUsage
        {
            Package = strategy,
            UploadsToday = uploadsToday,
            OwnedPhotos = ownedPhotos,
            RemainingUploadsToday = Math.Max(0, strategy.MaxUploadsPerDay - uploadsToday),
            RemainingTotalPhotos = Math.Max(0, strategy.MaxTotalPhotos - ownedPhotos)
        };
    }

    public async Task LockUserAsync(string userId)
    {
        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"""SELECT 1 FROM "AspNetUsers" WHERE "Id" = {userId} FOR UPDATE""");
    }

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

        var error = strategy.CheckFileSize(fileSizeBytes);

        if (error is not null)
        {
            return error;
        }

        error = strategy.CheckUploadsToday(await CountUploadsSinceAsync(userId, today));

        if (error is not null)
        {
            return error;
        }

        return strategy.CheckTotalPhotos(await _context.Photos.CountAsync(p => p.OwnerId == userId));
    }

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

    public async Task<bool> SetPackageNowAsync(string userId, string package)
    {
        var updatedRows = await _context.Users
            .Where(u => u.Id == userId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(u => u.CurrentPackage, package)
                .SetProperty(u => u.PendingPackage, (string?)null)
                .SetProperty(u => u.PendingPackageEffectiveAtUtc, (DateTime?)null));

        return updatedRows > 0;
    }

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
            await _activityPublisher.PublishAsync(activity);
        }
        else
        {
            _activationsAwaitingCommit.Add(activity);
        }
    }

    public async Task PublishCommittedActivationsAsync()
    {
        var activities = _activationsAwaitingCommit.ToList();
        _activationsAwaitingCommit.Clear();

        foreach (var activity in activities)
        {
            await _activityPublisher.PublishAsync(activity);
        }
    }

    public void DiscardUncommittedActivations()
    {
        _activationsAwaitingCommit.Clear();
    }
}

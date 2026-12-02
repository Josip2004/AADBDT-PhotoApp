using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Activity;
using PhotoApp.Api.Data;
using PhotoApp.Api.DTOs;
using PhotoApp.Api.Subscription;

namespace PhotoApp.Api.Admin;

// Read-only statistics about one user, for administrators.
// It reuses the existing services instead of repeating their rules:
// - AdminUserQueryService for the user's email, roles and effective package,
// - SubscriptionService for the package limits and the remaining quota.
// All counting is done by PostgreSQL. Nothing is written, and no pending package is activated.
public class AdminUserStatisticsService
{
    private readonly AppDbContext _context;
    private readonly AdminUserQueryService _userQueries;
    private readonly SubscriptionService _subscriptionService;

    public AdminUserStatisticsService(AppDbContext context, AdminUserQueryService userQueries, SubscriptionService subscriptionService)
    {
        _context = context;
        _userQueries = userQueries;
        _subscriptionService = subscriptionService;
    }

    // Returns null if the user does not exist.
    public async Task<AdminUserStatisticsResponse?> GetStatisticsAsync(string userId)
    {
        var user = await _userQueries.GetUserAsync(userId);

        if (user is null)
        {
            return null;
        }

        var today = DateTime.UtcNow.Date;

        // Uses the effective package, the same one the user would see.
        var quota = await _subscriptionService.GetQuotaUsageAsync(userId, user.CurrentPackage, today);

        var photosWithImageFiles = await _context.Photos
            .CountAsync(p => p.OwnerId == userId && p.StoredFilePath != null);

        var recordedUploadsTotal = await _context.UploadHistories
            .CountAsync(h => h.UserId == userId);

        return new AdminUserStatisticsResponse
        {
            UserId = user.Id,
            Email = user.Email,
            Roles = user.Roles,
            EffectivePackage = user.CurrentPackage,
            PendingPackage = user.PendingPackage,
            PendingPackageEffectiveAtUtc = user.PendingPackageEffectiveAtUtc,
            Photos = new AdminUserPhotoStatistics
            {
                OwnedPhotos = quota.OwnedPhotos,
                OwnedPhotosWithImageFiles = photosWithImageFiles,
                RecordedUploadsTotal = recordedUploadsTotal,
                RecordedUploadsToday = quota.UploadsToday
            },
            Subscription = new AdminUserQuotaStatistics
            {
                MaxPhotoSizeBytes = quota.Package.MaxPhotoSizeBytes,
                MaxUploadsPerDay = quota.Package.MaxUploadsPerDay,
                MaxTotalPhotos = quota.Package.MaxTotalPhotos,
                RemainingUploadsToday = quota.RemainingUploadsToday,
                RemainingTotalPhotos = quota.RemainingTotalPhotos
            },
            Activity = await GetActivityStatisticsAsync(userId)
        };
    }

    // One SQL query. Only rows whose UserId is this user are counted, which are the actions this user did.
    // When an administrator acts on this user, the row has the administrator's UserId
    // (this user's ID is only the target), so it is not counted here.
    private async Task<AdminUserActivityStatistics> GetActivityStatisticsAsync(string userId)
    {
        var statistics = await _context.ActivityLogs
            .Where(a => a.UserId == userId)
            .GroupBy(a => a.UserId)
            .Select(g => new AdminUserActivityStatistics
            {
                RecordedActivities = g.Count(),
                SuccessfulActivities = g.Count(a => a.IsSuccessful),
                FailedActivities = g.Count(a => !a.IsSuccessful),
                SuccessfulOriginalDownloads = g.Count(a => a.IsSuccessful && a.Action == ActivityActions.PhotoDownloadOriginal),
                SuccessfulProcessedDownloads = g.Count(a => a.IsSuccessful && a.Action == ActivityActions.PhotoDownloadProcessed),
                SuccessfulSearches = g.Count(a => a.IsSuccessful && a.Action == ActivityActions.PhotoSearch),
                SuccessfulPhotoEdits = g.Count(a => a.IsSuccessful && a.Action == ActivityActions.PhotoEdit),
                LastActivityAtUtc = g.Max(a => (DateTime?)a.TimestampUtc)
            })
            .FirstOrDefaultAsync();

        // No rows: every count is 0 and there is no last activity.
        return statistics ?? new AdminUserActivityStatistics();
    }
}

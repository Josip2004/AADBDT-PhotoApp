using PhotoApp.Api.Data;
using PhotoApp.Api.Models;

namespace PhotoApp.Api.Activity;

public class DatabaseActivityObserver : IActivityObserver
{
    private readonly IServiceScopeFactory _scopeFactory;

    public DatabaseActivityObserver(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task OnActivityAsync(ActivityEvent activity)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        context.ActivityLogs.Add(new ActivityLog
        {
            UserId = activity.UserId,
            ActorRole = activity.ActorRole,
            Action = activity.Action,
            TimestampUtc = activity.TimestampUtc,
            IsSuccessful = activity.IsSuccessful,
            StatusCode = activity.StatusCode,
            TargetType = activity.TargetType,
            TargetId = activity.TargetId,
            Details = activity.Details
        });

        await context.SaveChangesAsync(CancellationToken.None);
    }
}

using PhotoApp.Api.Data;
using PhotoApp.Api.Models;

namespace PhotoApp.Api.Activity;

// Observer pattern: a concrete observer. Saves each activity in the ActivityLogs table.
public class DatabaseActivityObserver : IActivityObserver
{
    private readonly IServiceScopeFactory _scopeFactory;

    public DatabaseActivityObserver(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;
    }

    public async Task OnActivityAsync(ActivityEvent activity)
    {
        // A separate DbContext, not the one used by the request. The log is saved on its own,
        // even if the request's database work failed, and it never joins the request's transaction.
        // That also means the log is not part of the business transaction (see the final report).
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

        // Not cancelled when the user closes the connection, so started actions are still logged.
        await context.SaveChangesAsync(CancellationToken.None);
    }
}

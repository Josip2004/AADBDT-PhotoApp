namespace PhotoApp.Api.Activity;

public class ApplicationLogObserver : IActivityObserver
{
    private readonly ILogger<ApplicationLogObserver> _logger;

    public ApplicationLogObserver(ILogger<ApplicationLogObserver> logger)
    {
        _logger = logger;
    }

    public Task OnActivityAsync(ActivityEvent activity)
    {
        _logger.LogInformation(
            "Activity {Action} by {ActorRole} {UserId} on {TargetType} {TargetId}: {Outcome} ({StatusCode}). {Details}",
            activity.Action,
            activity.ActorRole,
            activity.UserId ?? "-",
            activity.TargetType ?? "-",
            activity.TargetId ?? "-",
            activity.IsSuccessful ? "success" : "failed",
            activity.StatusCode,
            activity.Details ?? "");

        return Task.CompletedTask;
    }
}

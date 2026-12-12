namespace PhotoApp.Api.Activity;

public class ActivityPublisher
{
    private readonly IEnumerable<IActivityObserver> _observers;
    private readonly ILogger<ActivityPublisher> _logger;

    public ActivityPublisher(IEnumerable<IActivityObserver> observers, ILogger<ActivityPublisher> logger)
    {
        _observers = observers;
        _logger = logger;
    }

    public async Task PublishAsync(ActivityEvent activity)
    {
        foreach (var observer in _observers)
        {
            try
            {
                await observer.OnActivityAsync(activity);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Activity observer {Observer} failed for action {Action}. This observer did not record the activity.",
                    observer.GetType().Name, activity.Action);
            }
        }
    }
}

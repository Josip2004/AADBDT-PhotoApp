namespace PhotoApp.Api.Activity;

// Observer pattern: the Subject (publisher).
// Code that does something only reports "this happened". It does not know who listens.
// The observers are registered in Program.cs, and the publisher receives all of them,
// so a new observer can be added there without changing this class or the other observers.
public class ActivityPublisher
{
    private readonly IEnumerable<IActivityObserver> _observers;
    private readonly ILogger<ActivityPublisher> _logger;

    public ActivityPublisher(IEnumerable<IActivityObserver> observers, ILogger<ActivityPublisher> logger)
    {
        _observers = observers;
        _logger = logger;
    }

    // Notifies every observer, one after the other.
    // Logging must never break the user's request, so a failing observer is reported
    // through ILogger, and the next observers still receive the event.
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

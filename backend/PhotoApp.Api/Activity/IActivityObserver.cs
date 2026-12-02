namespace PhotoApp.Api.Activity;

// Observer pattern: the Observer interface.
// Everything that wants to react to an activity implements this one method.
public interface IActivityObserver
{
    Task OnActivityAsync(ActivityEvent activity);
}

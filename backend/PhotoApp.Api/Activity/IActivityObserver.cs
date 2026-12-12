namespace PhotoApp.Api.Activity;

public interface IActivityObserver
{
    Task OnActivityAsync(ActivityEvent activity);
}

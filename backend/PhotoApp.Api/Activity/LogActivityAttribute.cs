namespace PhotoApp.Api.Activity;

// Marks an endpoint as a logged action. ActivityMiddleware reads it and publishes one activity
// per request, including requests that fail, for example with 401 or 403.
// If the route has an {id}, it is saved as the target ID.
[AttributeUsage(AttributeTargets.Method)]
public class LogActivityAttribute : Attribute
{
    public LogActivityAttribute(string action, string? targetType = null)
    {
        Action = action;
        TargetType = targetType;
    }

    public string Action { get; }

    public string? TargetType { get; }
}

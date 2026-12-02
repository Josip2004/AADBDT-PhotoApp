namespace PhotoApp.Api.Activity;

// Lets an endpoint add information to the activity of the current request.
// The values are kept in HttpContext.Items and read by ActivityMiddleware when the request ends.
public static class ActivityContext
{
    private const string ItemsKey = "PhotoApp.ActivityInfo";

    public static void SetTarget(HttpContext httpContext, string targetType, string targetId)
    {
        var info = GetOrCreate(httpContext);
        info.TargetType = targetType;
        info.TargetId = targetId;
    }

    // Only short text written by the application. Never request bodies, passwords or tokens.
    public static void SetDetails(HttpContext httpContext, string? details)
    {
        GetOrCreate(httpContext).Details = details;
    }

    // Used only after a successful login. Before login the request has no user,
    // but the password check has just proved who it is.
    public static void SetActor(HttpContext httpContext, string userId, string actorRole)
    {
        var info = GetOrCreate(httpContext);
        info.UserId = userId;
        info.ActorRole = actorRole;
    }

    public static ActivityInfo? Get(HttpContext httpContext)
    {
        return httpContext.Items[ItemsKey] as ActivityInfo;
    }

    private static ActivityInfo GetOrCreate(HttpContext httpContext)
    {
        if (httpContext.Items[ItemsKey] is not ActivityInfo info)
        {
            info = new ActivityInfo();
            httpContext.Items[ItemsKey] = info;
        }

        return info;
    }
}

public class ActivityInfo
{
    public string? UserId { get; set; }

    public string? ActorRole { get; set; }

    public string? TargetType { get; set; }

    public string? TargetId { get; set; }

    public string? Details { get; set; }
}

namespace PhotoApp.Api.Activity;

public static class ActivityContext
{
    private const string ItemsKey = "PhotoApp.ActivityInfo";

    public static void SetTarget(HttpContext httpContext, string targetType, string targetId)
    {
        var info = GetOrCreate(httpContext);
        info.TargetType = targetType;
        info.TargetId = targetId;
    }

    public static void SetDetails(HttpContext httpContext, string? details)
    {
        GetOrCreate(httpContext).Details = details;
    }

    public static void SetActor(HttpContext httpContext, string userId, string actorRole)
    {
        var info = GetOrCreate(httpContext);
        info.UserId = userId;
        info.ActorRole = actorRole;
    }

    public static void MarkNotCompleted(HttpContext httpContext)
    {
        GetOrCreate(httpContext).NotCompleted = true;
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

    public bool NotCompleted { get; set; }
}

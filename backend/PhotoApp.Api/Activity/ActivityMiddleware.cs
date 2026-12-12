using System.Security.Claims;

namespace PhotoApp.Api.Activity;

public class ActivityMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ActivityMiddleware> _logger;

    public ActivityMiddleware(RequestDelegate next, ILogger<ActivityMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext httpContext, ActivityPublisher publisher)
    {
        var attribute = httpContext.GetEndpoint()?.Metadata.GetMetadata<LogActivityAttribute>();

        if (attribute is null || HttpMethods.IsOptions(httpContext.Request.Method))
        {
            await _next(httpContext);
            return;
        }

        var routeId = httpContext.Request.RouteValues["id"]?.ToString();
        var statusCode = StatusCodes.Status500InternalServerError;

        try
        {
            await _next(httpContext);
            statusCode = httpContext.Response.StatusCode;
        }
        finally
        {
            await PublishAsync(httpContext, publisher, attribute, routeId, statusCode);
        }
    }

    private async Task PublishAsync(HttpContext httpContext, ActivityPublisher publisher, LogActivityAttribute attribute, string? routeId, int statusCode)
    {
        try
        {
            var info = ActivityContext.Get(httpContext);
            var user = httpContext.User;

            var userId = info?.UserId ?? user.FindFirstValue(ClaimTypes.NameIdentifier);
            var actorRole = info?.ActorRole ?? GetActorRole(user);

            await publisher.PublishAsync(new ActivityEvent
            {
                UserId = userId,
                ActorRole = actorRole,
                Action = attribute.Action,
                TimestampUtc = DateTime.UtcNow,
                IsSuccessful = statusCode < 400 && info?.NotCompleted != true,
                StatusCode = statusCode,
                TargetType = info?.TargetType ?? (routeId is null ? null : attribute.TargetType),
                TargetId = info?.TargetId ?? (attribute.TargetType is null ? null : routeId),
                Details = ActivityEvent.CleanDetails(info?.Details)
            });
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Activity for {Action} could not be published.", attribute.Action);
        }
    }

    private static string GetActorRole(ClaimsPrincipal user)
    {
        if (user.Identity?.IsAuthenticated != true)
        {
            return ActorRoles.Anonymous;
        }

        return user.IsInRole(ActorRoles.Admin) ? ActorRoles.Admin : ActorRoles.User;
    }
}

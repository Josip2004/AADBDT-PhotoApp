namespace PhotoApp.Api.Auth;

public class SessionOriginGuard
{
    public const string RefusedMessage = "This request must come from the PhotoApp website.";

    private readonly RequestDelegate _next;
    private readonly string _frontendOrigin;

    public SessionOriginGuard(RequestDelegate next, ExternalAuthProviders providers)
    {
        _next = next;
        _frontendOrigin = providers.FrontendOrigin;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (NeedsFrontendOrigin(context) && !FrontendOrigin.IsRequestFrom(context.Request, _frontendOrigin))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync(RefusedMessage);
            return;
        }

        await _next(context);
    }

    private static bool NeedsFrontendOrigin(HttpContext context)
    {
        var request = context.Request;

        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method) || HttpMethods.IsOptions(request.Method)
            || HttpMethods.IsTrace(request.Method))
        {
            return false;
        }

        if (context.GetEndpoint()?.Metadata.GetMetadata<RequireFrontendOriginAttribute>() is not null)
        {
            return true;
        }

        if (request.Query.ContainsKey("useCookies"))
        {
            return true;
        }

        var authenticatedByBearer = request.Headers.Authorization.Count > 0 && context.User.Identity?.IsAuthenticated == true;
        return request.Cookies.ContainsKey(AuthenticationSetup.SessionCookieName) && !authenticatedByBearer;
    }
}

public static class UseCookiesQuery
{
    public static bool? Read(HttpRequest request)
    {
        if (!request.Query.TryGetValue("useCookies", out var values))
        {
            return false;
        }

        return values.Count == 1 && bool.TryParse(values[0], out var value) ? value : null;
    }
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public class RequireFrontendOriginAttribute : Attribute
{
}

public static class SessionOriginGuardExtensions
{
    public static IApplicationBuilder UseSessionOriginGuard(this IApplicationBuilder app) =>
        app.UseMiddleware<SessionOriginGuard>();
}

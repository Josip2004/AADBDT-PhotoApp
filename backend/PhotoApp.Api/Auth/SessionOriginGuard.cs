namespace PhotoApp.Api.Auth;

// CSRF protection for the browser session cookie.
//
// The browser adds the session cookie by itself, so a change request (POST, PUT, PATCH, DELETE) that carries it could
// have been started by another site. SameSite=Strict already stops other sites; this guard is the second layer and
// also covers other pages on the same site (for example another program on a different localhost port). It requires
// the exact frontend Origin (FrontendOrigin.IsRequestFrom) when an unsafe request
//   1. carries the session cookie and is not authenticated by a bearer token (a request with an Authorization header
//      but an invalid token is NOT exempt: an attacker could add any header value);
//   2. asks for a new session (?useCookies=true on login, external complete, register and link), even though no
//      session exists yet: this stops "login CSRF", where another site signs the browser into the attacker's account;
//   3. goes to an endpoint marked [RequireFrontendOrigin] (logout).
// Anything else is unchanged: anonymous requests without the cookie (registration, bearer login) and requests
// authenticated by a bearer token (the browser never adds that header by itself).
//
// It runs after UseAuthentication (it needs to know whether a bearer token was valid) and before UseAuthorization and
// the controllers, so a refused request never reaches any code that changes the database or the storage.
// GET, HEAD and OPTIONS (also CORS preflights, which UseCors answers before this) are never refused here.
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

        // Any useCookies value, also an invalid one: the request is about a browser session.
        if (request.Query.ContainsKey("useCookies"))
        {
            return true;
        }

        // The policy scheme sends every request with an Authorization header to the bearer handler, never to the
        // cookie, so "authenticated and has the header" means "authenticated by a valid bearer token".
        var authenticatedByBearer = request.Headers.Authorization.Count > 0 && context.User.Identity?.IsAuthenticated == true;
        return request.Cookies.ContainsKey(AuthenticationSetup.SessionCookieName) && !authenticatedByBearer;
    }
}

// The ?useCookies= switch of login and the external complete, register and link endpoints.
// Read by hand instead of as an action parameter: model binding would try to read a form body first, which changes
// the existing answers to wrong content types. Missing means false; exactly one value "true" or "false" (any letter
// case) is accepted; anything else (another value, an empty value, the switch twice) returns null = invalid.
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

// Marks an endpoint whose unsafe requests always need the exact frontend Origin (see SessionOriginGuard).
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public class RequireFrontendOriginAttribute : Attribute
{
}

public static class SessionOriginGuardExtensions
{
    // Call right after UseAuthentication and before UseAuthorization.
    public static IApplicationBuilder UseSessionOriginGuard(this IApplicationBuilder app) =>
        app.UseMiddleware<SessionOriginGuard>();
}

using System.Net.Http.Headers;

namespace PhotoApp.Api.Auth;

// The checks every external sign-in POST must pass before its cookie is even read (used from Step 9A.4).
//   - POST only
//   - an Origin header that is exactly the frontend origin. Browsers always send Origin with a cross-origin
//     POST, and a page on another site cannot fake it. A missing Origin is refused as well.
//   - Content-Type application/json (optionally with charset=utf-8). An HTML form cannot send that type
//     without a CORS preflight, which only the frontend origin passes.
// Together with SameSite=Lax on the cookie this is the CSRF protection for those endpoints.
public static class ExternalAuthRequestGuard
{
    public static ExternalRequestProblem Check(HttpRequest request, string frontendOrigin)
    {
        if (!HttpMethods.IsPost(request.Method))
        {
            return ExternalRequestProblem.WrongMethod;
        }

        if (!FrontendOrigin.IsRequestFrom(request, frontendOrigin))
        {
            return ExternalRequestProblem.WrongOrigin;
        }

        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType)
            || !string.Equals(contentType.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)
            || (contentType.CharSet is not null && !string.Equals(contentType.CharSet, "utf-8", StringComparison.OrdinalIgnoreCase)))
        {
            return ExternalRequestProblem.WrongContentType;
        }

        return ExternalRequestProblem.None;
    }
}

public enum ExternalRequestProblem
{
    None,
    WrongMethod,
    WrongOrigin,
    WrongContentType,
}

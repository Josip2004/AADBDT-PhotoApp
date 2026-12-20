using System.Net.Http.Headers;

namespace PhotoApp.Api.Auth;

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

namespace PhotoApp.Api.Auth;

// The one browser origin of the React app, from Frontend:Origin.
// It is used for CORS and as the only place the OAuth handlers redirect to,
// so a wrong value stops the application at startup instead of being guessed.
public static class FrontendOrigin
{
    public const string DefaultOrigin = "http://localhost:5173";

    public static string Read(IConfiguration configuration)
    {
        var value = configuration["Frontend:Origin"];

        if (string.IsNullOrWhiteSpace(value))
        {
            return DefaultOrigin;
        }

        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.AbsolutePath != "/"
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0
            || uri.UserInfo.Length > 0
            || value.Contains('*'))
        {
            throw new InvalidOperationException(
                "Frontend:Origin must be a single http or https origin without a path, for example http://localhost:5173.");
        }

        // For example "http://localhost:5173", without a trailing slash, as browsers send it in the Origin header.
        return uri.GetLeftPart(UriPartial.Authority);
    }

    // True only when the request has exactly one Origin header and it is exactly the frontend origin (same letters,
    // no trailing slash). A missing Origin, "null", a different or malformed origin, a list of origins or a repeated
    // header are all refused. Browsers send Origin with every cross-origin request and with every POST, PUT, PATCH and
    // DELETE, and a page on another site cannot change it. Used for CSRF protection (SessionOriginGuard and
    // ExternalAuthRequestGuard).
    public static bool IsRequestFrom(HttpRequest request, string frontendOrigin)
    {
        var origins = request.Headers.Origin;
        return origins.Count == 1 && string.Equals(origins[0], frontendOrigin, StringComparison.Ordinal);
    }
}

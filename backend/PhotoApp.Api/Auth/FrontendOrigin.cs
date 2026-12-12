namespace PhotoApp.Api.Auth;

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

        return uri.GetLeftPart(UriPartial.Authority);
    }

    public static bool IsRequestFrom(HttpRequest request, string frontendOrigin)
    {
        var origins = request.Headers.Origin;
        return origins.Count == 1 && string.Equals(origins[0], frontendOrigin, StringComparison.Ordinal);
    }
}

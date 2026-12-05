namespace PhotoApp.Api.Auth;

public static class CorsPolicies
{
    // Every normal API endpoint. Credentials are allowed so the browser can send the session cookie
    // (PhotoApp.Session), but only from the one frontend origin. Change requests that carry the cookie must also
    // pass SessionOriginGuard (CSRF protection).
    public const string Frontend = "Frontend";

    // Only the external sign-in endpoints. They read the temporary external sign-in cookie; they allow credentials
    // too, but fewer methods and headers than Frontend.
    public const string ExternalAuth = "ExternalAuth";

    // Both policies allow only the one frontend origin. Program.cs uses Frontend as the default
    // (app.UseCors(CorsPolicies.Frontend)); ExternalAuthController selects ExternalAuth with [EnableCors].
    public static IServiceCollection AddPhotoAppCors(this IServiceCollection services, string frontendOrigin)
    {
        return services.AddCors(options =>
        {
            options.AddPolicy(Frontend, policy =>
            {
                policy.WithOrigins(frontendOrigin)
                      .AllowAnyHeader()
                      .AllowAnyMethod()
                      // The session cookie. Never together with a wildcard origin (ASP.NET Core refuses that).
                      .AllowCredentials()
                      // Lets the React app read the download file name sent by the API.
                      .WithExposedHeaders("Content-Disposition");
            });

            // The browser may send the temporary external sign-in cookie, but only from the frontend origin,
            // only with GET and POST, and without an Authorization header.
            options.AddPolicy(ExternalAuth, policy =>
            {
                policy.WithOrigins(frontendOrigin)
                      .WithHeaders("Content-Type")
                      .WithMethods("GET", "POST")
                      .AllowCredentials();
            });
        });
    }
}

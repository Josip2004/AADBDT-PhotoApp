namespace PhotoApp.Api.Auth;

public static class CorsPolicies
{
    public const string Frontend = "Frontend";

    public const string ExternalAuth = "ExternalAuth";

    public static IServiceCollection AddPhotoAppCors(this IServiceCollection services, string frontendOrigin)
    {
        return services.AddCors(options =>
        {
            options.AddPolicy(Frontend, policy =>
            {
                policy.WithOrigins(frontendOrigin)
                      .AllowAnyHeader()
                      .AllowAnyMethod()
                      .AllowCredentials()
                      .WithExposedHeaders("Content-Disposition");
            });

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

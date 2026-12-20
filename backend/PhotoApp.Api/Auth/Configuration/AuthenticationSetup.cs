using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PhotoApp.Api.Activity;

namespace PhotoApp.Api.Auth;

public static class AuthenticationSetup
{
    public const string ExternalCookieName = "PhotoApp.External";

    public const string BearerOrSessionScheme = "PhotoApp.BearerOrSession";

    public const string SessionCookieName = "PhotoApp.Session";

    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(8);

    public static readonly TimeSpan SessionValidationInterval = TimeSpan.FromMinutes(5);

    public const string ExternalPathPrefix = "/api/auth/external";

    public static readonly TimeSpan ExternalCookieLifetime = TimeSpan.FromMinutes(10);

    public const string RedirectDone = "/?externalLogin=done";
    public const string RedirectCancelled = "/?externalLogin=cancelled";
    public const string RedirectFailed = "/?externalLogin=failed";

    public static ExternalAuthProviders AddPhotoAppAuthentication(
        this IServiceCollection services, IConfiguration configuration, string frontendOrigin)
    {
        var authentication = services.AddAuthentication(options =>
        {
            options.DefaultScheme = BearerOrSessionScheme;
            options.DefaultAuthenticateScheme = BearerOrSessionScheme;
            options.DefaultChallengeScheme = BearerOrSessionScheme;
            options.DefaultForbidScheme = BearerOrSessionScheme;
            options.DefaultSignInScheme = IdentityConstants.BearerScheme;
        });

        services.AddSensitiveAuthLogProtection();

        authentication.AddPolicyScheme(BearerOrSessionScheme, "Bearer token or browser session", options =>
        {
            options.ForwardDefaultSelector = context =>
                context.Request.Headers.Authorization.Count > 0 ? IdentityConstants.BearerScheme : IdentityConstants.ApplicationScheme;
            options.ForwardChallenge = IdentityConstants.BearerScheme;
        });

        authentication.AddBearerToken(IdentityConstants.BearerScheme);

        authentication.AddCookie(IdentityConstants.ApplicationScheme, options =>
        {
            options.Cookie.Name = SessionCookieName;
            options.Cookie.Path = "/";
            options.Cookie.Domain = null;
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.IsEssential = true;
            options.ExpireTimeSpan = SessionLifetime;
            options.SlidingExpiration = true;
            options.Events.OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            };
            options.Events.OnRedirectToAccessDenied = context =>
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            };
            options.Events.OnValidatePrincipal = context =>
                context.HttpContext.RequestServices.GetRequiredService<SessionStampValidator>().ValidateAsync(context);
        });

        authentication.AddCookie(IdentityConstants.TwoFactorRememberMeScheme, options =>
        {
            options.Cookie.Name = "PhotoApp.TwoFactorRememberMe";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.Events.OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            };
        });

        services.AddOptions<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme)
            .Configure<IServiceProvider>((options, provider) =>
                options.Cookie.SecurePolicy = provider.GetService<IHostEnvironment>()?.IsDevelopment() == true
                    ? CookieSecurePolicy.SameAsRequest
                    : CookieSecurePolicy.Always);

        services.Configure<SecurityStampValidatorOptions>(options => options.ValidationInterval = SessionValidationInterval);
        services.AddScoped<SessionStampValidator>();

        authentication.AddCookie(IdentityConstants.ExternalScheme, options =>
        {
            options.Cookie.Name = ExternalCookieName;
            options.Cookie.Path = ExternalPathPrefix;
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.Cookie.IsEssential = true;
            options.ExpireTimeSpan = ExternalCookieLifetime;
            options.SlidingExpiration = false;
            options.Events.OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            };
            options.Events.OnRedirectToAccessDenied = context =>
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            };
        });

        services.AddSingleton<IExternalIdentityAdapter, GoogleIdentityAdapter>();
        services.AddSingleton<IExternalIdentityAdapter, GitHubIdentityAdapter>();
        services.AddSingleton<ExternalIdentityReader>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ExternalAuthStateStore>();

        var enabled = new List<string>();
        var messages = new List<string>();

        if (!configuration.GetValue<bool>("ExternalAuth:Enabled"))
        {
            messages.Add("External authentication is disabled (ExternalAuth:Enabled is not true). No providers are registered.");
        }
        else
        {
            foreach (var provider in ExternalProviderNames.All)
            {
                var clientId = configuration[$"Authentication:{provider}:ClientId"]?.Trim();
                var clientSecret = configuration[$"Authentication:{provider}:ClientSecret"]?.Trim();
                var problem = FindConfigurationProblem(provider, clientId, clientSecret);

                if (problem is not null)
                {
                    messages.Add($"{provider} sign-in is not enabled: {problem}.");
                    continue;
                }

                if (provider == ExternalProviderNames.Google)
                {
                    authentication.AddGoogle(ExternalProviderNames.Google, options =>
                    {
                        ConfigureCommonOptions(options, clientId!, clientSecret!, "/signin-google", frontendOrigin);
                        options.AdditionalAuthorizationParameters["prompt"] = "select_account";
                    });
                }
                else
                {
                    authentication.AddOAuth(ExternalProviderNames.GitHub, ExternalProviderNames.GitHub, options =>
                    {
                        ConfigureCommonOptions(options, clientId!, clientSecret!, "/signin-github", frontendOrigin);
                        options.AuthorizationEndpoint = "https://github.com/login/oauth/authorize";
                        options.TokenEndpoint = "https://github.com/login/oauth/access_token";
                        options.UserInformationEndpoint = "https://api.github.com/user";
                        options.Scope.Add("user:email");
                    });
                }

                enabled.Add(provider);
                messages.Add($"{provider} sign-in is enabled.");
            }
        }

        var providers = new ExternalAuthProviders(enabled, messages, frontendOrigin);
        services.AddSingleton(providers);
        return providers;
    }

    public static string? FindConfigurationProblem(string provider, string? clientId, string? clientSecret)
    {
        if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
        {
            return "the client ID or client secret is missing";
        }

        if (!IsPlainValue(clientId) || !IsPlainValue(clientSecret))
        {
            return "the client ID or client secret has an invalid format";
        }

        if (provider == ExternalProviderNames.Google && !clientId.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal))
        {
            return "the client ID is not a Google OAuth client ID";
        }

        return null;
    }

    private static bool IsPlainValue(string value) =>
        value.Length <= 256 && value.All(c => c > ' ' && c < 127);

    private static void ConfigureCommonOptions(
        OAuthOptions options, string clientId, string clientSecret, string callbackName, string frontendOrigin)
    {
        options.ClientId = clientId;
        options.ClientSecret = clientSecret;
        options.CallbackPath = ExternalPathPrefix + callbackName;
        options.SignInScheme = IdentityConstants.ExternalScheme;
        options.UsePkce = true;
        options.SaveTokens = false;
        options.ClaimActions.Clear();

        options.Events.OnCreatingTicket = async context =>
        {
            if (!ExternalSignInAttempts.IsCurrent(context.HttpContext, context.Properties))
            {
                throw new InvalidOperationException("The callback does not belong to the browser's current external sign-in attempt.");
            }

            await ExternalSignInAttempts.EndAttemptAsync(context.HttpContext, deleteCookie: false);
            var services = context.HttpContext.RequestServices;
            var identity = await services.GetRequiredService<ExternalIdentityReader>().ReadAsync(context);
            var stateId = services.GetRequiredService<ExternalAuthStateStore>().Create();
            ExternalIdentityClaims.Replace(context.Identity!, identity, stateId);
        };

        options.Events.OnAccessDenied = async context =>
        {
            if (ExternalSignInAttempts.IsCurrent(context.HttpContext, context.Properties))
            {
                await ExternalSignInAttempts.EndAttemptAsync(context.HttpContext, deleteCookie: true);
            }

            context.Response.Redirect(frontendOrigin + RedirectCancelled);
            context.HandleResponse();
            await PublishFailureAsync(context.HttpContext, context.Scheme.Name, "cancelled on the provider's page");
        };

        options.Events.OnRemoteFailure = async context =>
        {
            if (ExternalSignInAttempts.IsCurrent(context.HttpContext, context.Properties))
            {
                await ExternalSignInAttempts.EndAttemptAsync(context.HttpContext, deleteCookie: true);
            }

            context.Response.Redirect(frontendOrigin + RedirectFailed);
            context.HandleResponse();
            await PublishFailureAsync(context.HttpContext, context.Scheme.Name, "provider sign-in failed");
        };
    }

    private static Task PublishFailureAsync(HttpContext httpContext, string provider, string outcome) =>
        httpContext.RequestServices.GetRequiredService<ActivityPublisher>().PublishAsync(new ActivityEvent
        {
            Action = ActivityActions.AuthExternalFailed,
            ActorRole = ActorRoles.Anonymous,
            TimestampUtc = DateTime.UtcNow,
            IsSuccessful = false,
            StatusCode = StatusCodes.Status302Found,
            Details = $"Provider {provider}; {outcome}",
        });
}

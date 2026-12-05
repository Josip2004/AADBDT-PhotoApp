using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PhotoApp.Api.Activity;

namespace PhotoApp.Api.Auth;

// All authentication schemes of the API, in one place:
//   - "PhotoApp.BearerOrSession" (a policy scheme): the default for authentication, challenge and forbid. It only
//     chooses one of the two schemes below for each request, so every [Authorize] endpoint (also the Admin role
//     check) works the same with both, answers 401 or 403, and never redirects to Google, GitHub or a login page:
//       a request with an Authorization header  -> Identity bearer tokens, and only them. An invalid or expired
//                                                  token is a 401; the session cookie is NOT used as a fallback.
//       any other request                       -> the browser session cookie.
//   - Identity bearer tokens: unchanged, for API clients and the tests (login without ?useCookies=true).
//   - The browser session cookie PhotoApp.Session (Identity's application cookie): HttpOnly, SameSite=Strict, 8 hours,
//     sliding. Issued only by login, external complete, register and link with ?useCookies=true. CSRF protection for it
//     is in SessionOriginGuard; the user, password and roles are checked again every 5 minutes (SessionStampValidator).
//   - The temporary external sign-in cookie: holds the result of a Google or GitHub sign-in for a few
//     minutes until the React app finishes it. It is never a default, so it cannot authorize the API.
//   - Google and GitHub: registered only when enabled and correctly configured.
public static class AuthenticationSetup
{
    public const string ExternalCookieName = "PhotoApp.External";

    // The default scheme: chooses bearer tokens or the session cookie for each request (see above).
    public const string BearerOrSessionScheme = "PhotoApp.BearerOrSession";

    public const string SessionCookieName = "PhotoApp.Session";

    // The browser session ends 8 hours after the last use (sliding), and when the browser is closed (no expiry date
    // is sent with the cookie). The 8 hours are stored inside the encrypted cookie and checked by the server.
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(8);

    // How often a session cookie is checked against the database (SessionStampValidator).
    public static readonly TimeSpan SessionValidationInterval = TimeSpan.FromMinutes(5);

    // Every external sign-in address starts with this path. The cookie is limited to it,
    // so the browser does not even send it to the normal API endpoints.
    public const string ExternalPathPrefix = "/api/auth/external";

    public static readonly TimeSpan ExternalCookieLifetime = TimeSpan.FromMinutes(10);

    // Where the browser goes after the provider's callback: always the frontend origin plus one of these.
    // No token, code, state or provider data is ever put into these addresses.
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
            // Nothing signs in without naming its scheme (login and the external endpoints set it on SignInManager).
            options.DefaultSignInScheme = IdentityConstants.BearerScheme;
        });

        // Sign-in secrets never reach a log sink, whatever the configured levels (see SensitiveAuthLogging).
        services.AddSensitiveAuthLogProtection();

        authentication.AddPolicyScheme(BearerOrSessionScheme, "Bearer token or browser session", options =>
        {
            // Any Authorization header means "this request uses a bearer token". Choosing by the header alone keeps
            // the rule simple: a wrong token can never be rescued by a cookie the browser happens to send.
            options.ForwardDefaultSelector = context =>
                context.Request.Headers.Authorization.Count > 0 ? IdentityConstants.BearerScheme : IdentityConstants.ApplicationScheme;
            // A missing login is always answered like before: 401 with "WWW-Authenticate: Bearer", never a redirect.
            // (Forbid still goes to the chosen scheme; both answer a plain 403.)
            options.ForwardChallenge = IdentityConstants.BearerScheme;
        });

        authentication.AddBearerToken(IdentityConstants.BearerScheme);

        authentication.AddCookie(IdentityConstants.ApplicationScheme, options =>
        {
            options.Cookie.Name = SessionCookieName;
            options.Cookie.Path = "/";
            // No Domain: a host-only cookie, sent only to the API's own host name.
            options.Cookie.Domain = null;
            options.Cookie.HttpOnly = true;
            // Never sent with a request that another site starts (links, forms, images, scripts).
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.IsEssential = true;
            // Cookie.SecurePolicy depends on the environment: see the Configure call below.
            options.ExpireTimeSpan = SessionLifetime;
            options.SlidingExpiration = true;
            // This is an API: answer 401 and 403, never redirect to a login or access-denied page.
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
            // Identity's security stamp check, plus the account checks it does not do (see SessionStampValidator).
            options.Events.OnValidatePrincipal = context =>
                context.HttpContext.RequestServices.GetRequiredService<SessionStampValidator>().ValidateAsync(context);
        });

        // Registered only because Identity's SecurityStampValidator signs this scheme out whenever it rejects a session
        // (without it, the rejection itself fails with an exception). PhotoApp has no two-factor sign-in, so this cookie
        // is never issued and never authenticates anything: it is not a default and the policy scheme never selects it.
        // (The same rejection also signs out the external cookie, which only ends an unfinished Google or GitHub sign-in.)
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

        // Secure on HTTPS requests in Development (the local API also runs on http://localhost), always elsewhere.
        // Without a known environment the safe choice is used.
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
            // Sent when the provider redirects back (a top-level navigation), but not with cross-site POSTs.
            options.Cookie.SameSite = SameSiteMode.Lax;
            // Secure whenever the request is HTTPS. Local development uses http://localhost.
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.Cookie.IsEssential = true;
            // The expiry is stored inside the encrypted cookie and checked by the server,
            // so an old cookie stops working even if the browser keeps it.
            options.ExpireTimeSpan = ExternalCookieLifetime;
            options.SlidingExpiration = false;
            // This is an API: never redirect to a login or access-denied page.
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

        // Adapter pattern: one adapter per provider, and the client that uses them when a provider signs someone in.
        services.AddSingleton<IExternalIdentityAdapter, GoogleIdentityAdapter>();
        services.AddSingleton<IExternalIdentityAdapter, GitHubIdentityAdapter>();
        services.AddSingleton<ExternalIdentityReader>();
        // Single-use state for each finished provider sign-in (in memory, see ExternalAuthStateStore).
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ExternalAuthStateStore>();

        var enabled = new List<string>();
        var messages = new List<string>();

        // Missing means disabled. A value that is not true or false stops the application at startup.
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
                        // Google's default scopes are openid, profile and email.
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
                        // Read-only access to the user's email addresses, including private ones and their verified flag.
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

    // Returns why the configuration cannot work, or null when it is complete.
    // The reason never contains the configured values.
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

    // Printable ASCII without spaces, as OAuth client IDs and secrets are.
    private static bool IsPlainValue(string value) =>
        value.Length <= 256 && value.All(c => c > ' ' && c < 127);

    private static void ConfigureCommonOptions(
        OAuthOptions options, string clientId, string clientSecret, string callbackName, string frontendOrigin)
    {
        options.ClientId = clientId;
        options.ClientSecret = clientSecret;
        // The provider redirects back here. It must be registered exactly like this at Google or GitHub.
        options.CallbackPath = ExternalPathPrefix + callbackName;
        // The sign-in result goes into the temporary external cookie, never into a bearer token directly.
        options.SignInScheme = IdentityConstants.ExternalScheme;
        // PKCE is required. It is never switched off quietly; a provider that rejects it must be reported.
        options.UsePkce = true;
        // The provider's access token is used only during the callback and is never stored.
        options.SaveTokens = false;
        // Provider data becomes claims only through our adapters (OnCreatingTicket below), never automatically.
        options.ClaimActions.Clear();

        // Right after the code was exchanged for a token: the adapter for this provider turns the provider's
        // answer into an ExternalIdentity, which replaces every claim, together with a new single-use state ID.
        // If the answer cannot be used, the exception ends in OnRemoteFailure (externalLogin=failed).
        // Only a callback of the browser's current attempt may sign in (ExternalSignInAttempts). A stale one throws
        // here, before the provider's answer is read, and ends in OnRemoteFailure, which then changes nothing.
        options.Events.OnCreatingTicket = async context =>
        {
            if (!ExternalSignInAttempts.IsCurrent(context.HttpContext, context.Properties))
            {
                throw new InvalidOperationException("The callback does not belong to the browser's current external sign-in attempt.");
            }

            // The browser's previous external sign-in ends here; the handler then replaces its cookie with the new one.
            await ExternalSignInAttempts.EndAttemptAsync(context.HttpContext, deleteCookie: false);
            var services = context.HttpContext.RequestServices;
            var identity = await services.GetRequiredService<ExternalIdentityReader>().ReadAsync(context);
            var stateId = services.GetRequiredService<ExternalAuthStateStore>().Create();
            ExternalIdentityClaims.Replace(context.Identity!, identity, stateId);
        };

        // The user cancelled on the provider's page. For the current attempt, the browser's previous external sign-in
        // ends too (state invalidated, cookies deleted); a stale callback changes nothing.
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

        // Invalid or expired state, a missing correlation cookie, a provider error or a stale callback.
        // No details are passed on; the fixed frontend address is the only redirect target. Only a failure of the
        // current attempt ends the browser's previous external sign-in; a forged or stale callback changes nothing.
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

    // The callback is handled by the authentication handler, not by a controller, so ActivityMiddleware does not
    // see it; the failure is published here. Only the provider name and a fixed text: never the provider's error
    // message, the code, the state or anything from the provider's answer.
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

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using PhotoApp.Api.Activity;
using PhotoApp.Api.Auth;
using PhotoApp.Api.DTOs;
using PhotoApp.Api.Models;

namespace PhotoApp.Api.Controllers;

// Google and GitHub sign-in.
//
//   GET  providers         which providers can be used ([] when disabled)
//   GET  {provider}/start  full-page navigation from the React app; redirects to Google or GitHub
//   (the provider redirects back to signin-google / signin-github, handled by the authentication handler, which
//    stores the result in the temporary external cookie and redirects to the frontend with ?externalLogin=done)
//   POST complete          a returning user gets a bearer token; otherwise the answer names the next step
//   POST register          {"package"}: creates the account, then a bearer token
//   POST link              {"password"}: links the provider to the existing password account, then a bearer token
// With ?useCookies=true (the browser), each of the three POSTs signs in with the browser session cookie instead:
// the success answer is 204 without a body (no access or refresh token). Every other answer is the same in both modes.
//
// Every POST goes through the same steps (RunAsync), in this order:
//   1. ExternalAuthRequestGuard (POST, the frontend Origin, JSON), a valid ?useCookies= value and a well-formed body
//   2. the external cookie, authenticated explicitly (it is never a default scheme) and its claims checked
//   3. ExternalAuthStateStore.TryBegin: exactly one request at a time may use this sign-in
//   4. ExternalLoginService (its own database transaction)
//   5. success: Complete, clear the cookie, bearer token or session cookie | retryable: Release | terminal or error: Revoke, clear the cookie
// Nothing from the request body chooses the provider, the account, the email or a role.
[ApiController]
[Route(AuthenticationSetup.ExternalPathPrefix)]
[EnableCors(CorsPolicies.ExternalAuth)]
public class ExternalAuthController : ControllerBase
{
    // A register or link body is tiny. Anything larger is refused before it is read completely.
    private const int MaxBodyBytes = 4096;

    private static readonly JsonSerializerOptions BodyOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        // {"package":"FREE","package":"GOLD"} is ambiguous: refused (also with different letter case).
        AllowDuplicateProperties = false,
    };

    private readonly ExternalAuthProviders _providers;
    private readonly ExternalAuthStateStore _states;
    private readonly ExternalLoginService _externalLogins;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SignInManager<ApplicationUser> _signInManager;
    private readonly ILogger<ExternalAuthController> _logger;

    public ExternalAuthController(
        ExternalAuthProviders providers,
        ExternalAuthStateStore states,
        ExternalLoginService externalLogins,
        UserManager<ApplicationUser> userManager,
        SignInManager<ApplicationUser> signInManager,
        ILogger<ExternalAuthController> logger)
    {
        _providers = providers;
        _states = states;
        _externalLogins = externalLogins;
        _userManager = userManager;
        _signInManager = signInManager;
        _logger = logger;
    }

    // For example ["Google", "GitHub"], or [] when external sign-in is disabled or not configured.
    [HttpGet("providers")]
    public IActionResult Providers()
    {
        return Ok(_providers.Enabled);
    }

    // Only the known provider names, and only when that provider is enabled; everything else is 404.
    // The address the browser returns to is fixed here; the browser cannot choose it.
    // Starting ends the browser's previous external sign-in (see ExternalSignInAttempts).
    [HttpGet("{provider}/start")]
    public async Task<IActionResult> Start(string provider)
    {
        var scheme = ExternalProviderNames.All.FirstOrDefault(name => string.Equals(name, provider, StringComparison.OrdinalIgnoreCase));

        if (scheme is null || !_providers.IsEnabled(scheme))
        {
            return NotFound();
        }

        DisableCaching();
        var properties = new AuthenticationProperties { RedirectUri = _providers.FrontendOrigin + AuthenticationSetup.RedirectDone };
        await ExternalSignInAttempts.BeginAsync(HttpContext, properties);
        return Challenge(properties, scheme);
    }

    [HttpPost("complete")]
    [RequestSizeLimit(MaxBodyBytes)]
    [LogActivity(ActivityActions.AuthExternalLogin)]
    public Task<IActionResult> Complete() =>
        RunAsync<ExternalCompleteRequest>((identity, _) => _externalLogins.FindAsync(identity));

    [HttpPost("register")]
    [RequestSizeLimit(MaxBodyBytes)]
    [LogActivity(ActivityActions.AuthExternalRegister)]
    public Task<IActionResult> Register() =>
        RunAsync<ExternalRegisterRequest>((identity, body) => _externalLogins.RegisterAsync(identity, body.Package));

    [HttpPost("link")]
    [RequestSizeLimit(MaxBodyBytes)]
    [LogActivity(ActivityActions.AuthExternalLink)]
    public Task<IActionResult> Link() =>
        RunAsync<ExternalLinkRequest>((identity, body) => _externalLogins.LinkAsync(identity, body.Password));

    private async Task<IActionResult> RunAsync<TBody>(Func<ExternalIdentity, TBody, Task<ExternalLoginResult>> operation)
        where TBody : class
    {
        // Answers of these endpoints (tokens, sign-in steps) must never be cached by the browser or a proxy.
        DisableCaching();

        // 1. Request checks. Nothing has been read or reserved yet, so a refused request changes nothing.
        var problem = ExternalAuthRequestGuard.Check(Request, _providers.FrontendOrigin);

        if (problem != ExternalRequestProblem.None)
        {
            ActivityContext.SetDetails(HttpContext, $"Refused request: {problem}");
            return Answer(problem switch
            {
                ExternalRequestProblem.WrongMethod => StatusCodes.Status405MethodNotAllowed,
                ExternalRequestProblem.WrongContentType => StatusCodes.Status415UnsupportedMediaType,
                _ => StatusCodes.Status403Forbidden,
            }, "invalidRequest");
        }

        // Bearer token or browser session cookie on success (see UseCookiesQuery). Checked before anything is read.
        if (UseCookiesQuery.Read(Request) is not { } useCookies)
        {
            ActivityContext.SetDetails(HttpContext, "Refused request: invalid useCookies");
            return Answer(StatusCodes.Status400BadRequest, "invalidRequest");
        }

        var body = await ReadBodyAsync<TBody>();

        if (body is null)
        {
            ActivityContext.SetDetails(HttpContext, "Refused request: invalid body");
            return Answer(StatusCodes.Status400BadRequest, "invalidRequest");
        }

        // 2. The external cookie: missing, forged, expired or with unexpected claims are all the same answer.
        var cookie = await HttpContext.AuthenticateAsync(IdentityConstants.ExternalScheme);
        var signIn = cookie.Succeeded ? ExternalIdentityClaims.Read(cookie.Principal) : null;

        if (signIn is null)
        {
            ActivityContext.SetDetails(HttpContext, "No valid external sign-in");
            await ClearExternalCookieAsync();
            return Answer(StatusCodes.Status401Unauthorized, "signInExpired");
        }

        var provider = signIn.Identity.Provider;

        // 3. Reserve the sign-in state.
        var reservation = _states.TryBegin(signIn.StateId);

        if (reservation.Status == StateReservationStatus.InProgress)
        {
            // Another request with the same cookie is running. It owns the state and the cookie: touch neither.
            ActivityContext.SetDetails(HttpContext, $"Provider {provider}; another request is in progress");
            return Answer(StatusCodes.Status409Conflict, "inProgress");
        }

        if (reservation.Status == StateReservationStatus.Unavailable)
        {
            // Already used, revoked, replaced or expired: this cookie can never work again.
            if (_states.WasInvalidated(signIn.StateId))
            {
                // Replaced by a newer sign-in of this browser, which owns the browser's cookie now: leave it alone.
                ActivityContext.SetDetails(HttpContext, $"Provider {provider}; sign-in was replaced by a newer one");
                return Answer(StatusCodes.Status401Unauthorized, "signInExpired");
            }

            ActivityContext.SetDetails(HttpContext, $"Provider {provider}; sign-in already used or expired");
            await ClearExternalCookieAsync();
            return Answer(StatusCodes.Status401Unauthorized, "signInExpired");
        }

        var stateId = signIn.StateId;
        var token = reservation.Token!;

        try
        {
            // 4. The business operation. It commits or rolls back its own transaction before it returns.
            var result = await operation(signIn.Identity, body);

            // 5. The outcome.
            if (result.Succeeded)
            {
                return await FinishSuccessAsync(result, stateId, token, provider, useCookies);
            }

            if (IsRetryable(result.Status))
            {
                if (!_states.Release(stateId, token))
                {
                    // The state expired or was replaced during the operation: a retry with this cookie cannot work.
                    return await EndedMeanwhileAsync(stateId, provider, $"{Describe(result.Status)}; sign-in {{0}} meanwhile");
                }

                // Released with its original expiry. The cookie stays, so the user can register or retry.
                ActivityContext.SetDetails(HttpContext, $"Provider {provider}; {Describe(result.Status)}");
                ActivityContext.MarkNotCompleted(HttpContext);
                return Answer(StatusFor(result.Status), CodeFor(result.Status));
            }

            // Terminal: this external sign-in is over.
            _states.Revoke(stateId, token);
            ActivityContext.SetDetails(HttpContext, $"Provider {provider}; {Describe(result.Status)}");
            await ClearExternalCookieAsync();
            return Answer(StatusFor(result.Status), CodeFor(result.Status));
        }
        catch (Exception exception)
        {
            // The service has rolled back its transaction. Exception messages (also of inner exceptions from Identity,
            // Npgsql or an HTTP handler) can contain data of the request, so only their types, database error codes and
            // stack trace are logged; the client gets only a general answer.
            _logger.LogError("External sign-in failed unexpectedly (provider {Provider}). The sign-in state was revoked. {Failure}",
                provider, SensitiveAuthLogging.DescribeException(exception));
            _states.Revoke(stateId, token);
            ActivityContext.SetDetails(HttpContext, $"Provider {provider}; unexpected error");
            await ClearExternalCookieAsync();
            return Answer(StatusCodes.Status500InternalServerError, "error");
        }
        finally
        {
            // Whatever happened above (also a cancelled request), this request's reservation does not stay.
            // After Complete, Release or Revoke this does nothing: a released state has no reservation token any
            // more, so the token of this request cannot remove it.
            _states.Revoke(stateId, token);
        }
    }

    private async Task<IActionResult> FinishSuccessAsync(ExternalLoginResult result, string stateId, string token, string provider, bool useCookies)
    {
        var user = result.User!;

        // Identity's sign-in rules once more, right before the token: the account may have been locked meanwhile.
        if (await _userManager.IsLockedOutAsync(user) || !await _signInManager.CanSignInAsync(user))
        {
            _states.Revoke(stateId, token);
            ActivityContext.SetDetails(HttpContext, $"Provider {provider}; account may not sign in");
            await ClearExternalCookieAsync();
            return Answer(StatusCodes.Status403Forbidden, "notAllowed");
        }

        // The client is gone: issue no token. The database change (a new account or link) is already committed;
        // the next provider sign-in finds the account through its link.
        if (HttpContext.RequestAborted.IsCancellationRequested)
        {
            _states.Revoke(stateId, token);
            ActivityContext.SetDetails(HttpContext, $"Provider {provider}; request cancelled, no token issued");
            ActivityContext.MarkNotCompleted(HttpContext);
            return new EmptyResult();
        }

        // Only the request holding the reservation, and only before the state expires or is replaced, may finish.
        if (!_states.Complete(stateId, token))
        {
            return await EndedMeanwhileAsync(stateId, provider, $"{Describe(result.Status)}, but the sign-in {{0}} before completion; no token issued");
        }

        var isAdmin = await _userManager.IsInRoleAsync(user, ActorRoles.Admin);
        ActivityContext.SetActor(HttpContext, user.Id, isAdmin ? ActorRoles.Admin : ActorRoles.User);
        ActivityContext.SetDetails(HttpContext, result.Status == ExternalLoginStatus.Registered
            ? $"Provider {provider}; registered with package {user.CurrentPackage}"
            : $"Provider {provider}; {Describe(result.Status)}");

        if (result.Status != ExternalLoginStatus.SignedIn)
        {
            ActivityContext.SetTarget(HttpContext, ActivityTargets.User, user.Id);
        }

        // The cookie is cleared first: the bearer handler writes the response body, after which no header can change.
        await ClearExternalCookieAsync();

        // The same bearer tokens or session cookie as POST /api/auth/login. The principal is built from the PhotoApp
        // user and its roles in the Identity store; nothing from the provider is copied into it. SignInAsync itself
        // checks nothing, which is why the sign-in rules were checked above.
        _signInManager.AuthenticationScheme = useCookies ? IdentityConstants.ApplicationScheme : IdentityConstants.BearerScheme;
        await _signInManager.SignInAsync(user, isPersistent: false);

        // Session cookie: 204 without a body. Bearer: the bearer handler has already written the token JSON.
        return useCookies ? NoContent() : new EmptyResult();
    }

    // The reservation was lost during the operation: the state expired, or a newer sign-in of this browser replaced it
    // (then the browser's cookie belongs to that newer sign-in and is left alone). No token in either case.
    private async Task<IActionResult> EndedMeanwhileAsync(string stateId, string provider, string details)
    {
        var replaced = _states.WasInvalidated(stateId);
        ActivityContext.SetDetails(HttpContext, $"Provider {provider}; {string.Format(details, replaced ? "was replaced" : "expired")}");

        if (!replaced)
        {
            await ClearExternalCookieAsync();
        }

        return Answer(StatusCodes.Status401Unauthorized, "signInExpired");
    }

    // The body must be one JSON object of the expected shape. Returns null for anything else
    // (empty, not JSON, wrong types, unknown or duplicate properties, trailing data, too large).
    private async Task<TBody?> ReadBodyAsync<TBody>() where TBody : class
    {
        try
        {
            return await JsonSerializer.DeserializeAsync<TBody>(Request.Body, BodyOptions, HttpContext.RequestAborted);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (BadHttpRequestException)
        {
            return null;
        }
    }

    private Task ClearExternalCookieAsync() => HttpContext.SignOutAsync(IdentityConstants.ExternalScheme);

    private void DisableCaching()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
    }

    private ObjectResult Answer(int statusCode, string status) =>
        StatusCode(statusCode, new ExternalAuthStatusResponse(status));

    // Wrong input or a next step: the same external sign-in can be used again.
    private static bool IsRetryable(ExternalLoginStatus status) => status is
        ExternalLoginStatus.RegistrationRequired or ExternalLoginStatus.LinkRequired or
        ExternalLoginStatus.InvalidPackage or ExternalLoginStatus.WrongPassword;

    private static int StatusFor(ExternalLoginStatus status) => status switch
    {
        ExternalLoginStatus.RegistrationRequired or ExternalLoginStatus.LinkRequired => StatusCodes.Status200OK,
        ExternalLoginStatus.InvalidPackage or ExternalLoginStatus.WrongPassword => StatusCodes.Status400BadRequest,
        ExternalLoginStatus.EmailUnavailable or ExternalLoginStatus.EmailNotVerified or ExternalLoginStatus.EmailNotAllowed
            or ExternalLoginStatus.LockedOut or ExternalLoginStatus.NotAllowed => StatusCodes.Status403Forbidden,
        _ => StatusCodes.Status409Conflict,
    };

    // The value of "status" in the answer. A fixed list; the React app shows its own text for each.
    private static string CodeFor(ExternalLoginStatus status) => status switch
    {
        ExternalLoginStatus.RegistrationRequired => "registrationRequired",
        ExternalLoginStatus.LinkRequired => "linkRequired",
        ExternalLoginStatus.InvalidPackage => "invalidPackage",
        ExternalLoginStatus.WrongPassword => "wrongPassword",
        ExternalLoginStatus.PasswordlessAccountExists => "useOtherProvider",
        ExternalLoginStatus.EmailUnavailable => "emailUnavailable",
        ExternalLoginStatus.EmailNotVerified => "emailNotVerified",
        ExternalLoginStatus.EmailNotAllowed => "emailNotAllowed",
        ExternalLoginStatus.LockedOut => "lockedOut",
        ExternalLoginStatus.NotAllowed => "notAllowed",
        ExternalLoginStatus.AlreadyLinked => "alreadyLinked",
        ExternalLoginStatus.ProviderAlreadyLinkedToAccount => "providerAlreadyLinked",
        ExternalLoginStatus.AccountChanged => "accountChanged",
        _ => "conflict",
    };

    // Short text for the activity log. Never an email, a provider key or anything the user typed.
    private static string Describe(ExternalLoginStatus status) => status switch
    {
        ExternalLoginStatus.SignedIn => "signed in",
        ExternalLoginStatus.Registered => "registered",
        ExternalLoginStatus.Linked => "linked to the existing account",
        ExternalLoginStatus.RegistrationRequired => "registration required, not signed in",
        ExternalLoginStatus.LinkRequired => "password required to link, not signed in",
        _ => CodeFor(status),
    };
}

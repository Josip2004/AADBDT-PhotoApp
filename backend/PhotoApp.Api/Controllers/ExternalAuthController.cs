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

[ApiController]
[Route(AuthenticationSetup.ExternalPathPrefix)]
[EnableCors(CorsPolicies.ExternalAuth)]
public class ExternalAuthController : ControllerBase
{
    private const int MaxBodyBytes = 4096;

    private static readonly JsonSerializerOptions BodyOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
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

    [HttpGet("providers")]
    public IActionResult Providers()
    {
        return Ok(_providers.Enabled);
    }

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
        DisableCaching();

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

        var cookie = await HttpContext.AuthenticateAsync(IdentityConstants.ExternalScheme);
        var signIn = cookie.Succeeded ? ExternalIdentityClaims.Read(cookie.Principal) : null;

        if (signIn is null)
        {
            ActivityContext.SetDetails(HttpContext, "No valid external sign-in");
            await ClearExternalCookieAsync();
            return Answer(StatusCodes.Status401Unauthorized, "signInExpired");
        }

        var provider = signIn.Identity.Provider;

        var reservation = _states.TryBegin(signIn.StateId);

        if (reservation.Status == StateReservationStatus.InProgress)
        {
            ActivityContext.SetDetails(HttpContext, $"Provider {provider}; another request is in progress");
            return Answer(StatusCodes.Status409Conflict, "inProgress");
        }

        if (reservation.Status == StateReservationStatus.Unavailable)
        {
            if (_states.WasInvalidated(signIn.StateId))
            {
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
            var result = await operation(signIn.Identity, body);

            if (result.Succeeded)
            {
                return await FinishSuccessAsync(result, stateId, token, provider, useCookies);
            }

            if (IsRetryable(result.Status))
            {
                if (!_states.Release(stateId, token))
                {
                    return await EndedMeanwhileAsync(stateId, provider, $"{Describe(result.Status)}; sign-in {{0}} meanwhile");
                }

                ActivityContext.SetDetails(HttpContext, $"Provider {provider}; {Describe(result.Status)}");
                ActivityContext.MarkNotCompleted(HttpContext);
                return Answer(StatusFor(result.Status), CodeFor(result.Status));
            }

            _states.Revoke(stateId, token);
            ActivityContext.SetDetails(HttpContext, $"Provider {provider}; {Describe(result.Status)}");
            await ClearExternalCookieAsync();
            return Answer(StatusFor(result.Status), CodeFor(result.Status));
        }
        catch (Exception exception)
        {
            _logger.LogError("External sign-in failed unexpectedly (provider {Provider}). The sign-in state was revoked. {Failure}",
                provider, SensitiveAuthLogging.DescribeException(exception));
            _states.Revoke(stateId, token);
            ActivityContext.SetDetails(HttpContext, $"Provider {provider}; unexpected error");
            await ClearExternalCookieAsync();
            return Answer(StatusCodes.Status500InternalServerError, "error");
        }
        finally
        {
            _states.Revoke(stateId, token);
        }
    }

    private async Task<IActionResult> FinishSuccessAsync(ExternalLoginResult result, string stateId, string token, string provider, bool useCookies)
    {
        var user = result.User!;

        if (await _userManager.IsLockedOutAsync(user) || !await _signInManager.CanSignInAsync(user))
        {
            _states.Revoke(stateId, token);
            ActivityContext.SetDetails(HttpContext, $"Provider {provider}; account may not sign in");
            await ClearExternalCookieAsync();
            return Answer(StatusCodes.Status403Forbidden, "notAllowed");
        }

        if (HttpContext.RequestAborted.IsCancellationRequested)
        {
            _states.Revoke(stateId, token);
            ActivityContext.SetDetails(HttpContext, $"Provider {provider}; request cancelled, no token issued");
            ActivityContext.MarkNotCompleted(HttpContext);
            return new EmptyResult();
        }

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

        await ClearExternalCookieAsync();

        _signInManager.AuthenticationScheme = useCookies ? IdentityConstants.ApplicationScheme : IdentityConstants.BearerScheme;
        await _signInManager.SignInAsync(user, isPersistent: false);

        return useCookies ? NoContent() : new EmptyResult();
    }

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

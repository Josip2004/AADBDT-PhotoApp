using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using PhotoApp.Api.Activity;
using PhotoApp.Api.Auth;
using PhotoApp.Api.Data;
using PhotoApp.Api.DTOs;
using PhotoApp.Api.Models;
using PhotoApp.Api.Subscription;

namespace PhotoApp.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AuthController : ControllerBase
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SignInManager<ApplicationUser> _signInManager;
    private readonly SubscriptionService _subscriptionService;
    private readonly AppDbContext _context;

    public AuthController(
        UserManager<ApplicationUser> userManager,
        SignInManager<ApplicationUser> signInManager,
        SubscriptionService subscriptionService,
        AppDbContext context)
    {
        _userManager = userManager;
        _signInManager = signInManager;
        _subscriptionService = subscriptionService;
        _context = context;
    }

    [HttpPost("register")]
    [LogActivity(ActivityActions.AuthRegister)]
    public async Task<IActionResult> Register(RegisterRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.Password))
        {
            return BadRequest("Email and password are required.");
        }

        var package = request.Package ?? "FREE";

        if (!_subscriptionService.IsValidPackage(package))
        {
            return BadRequest(new[] { "Unknown package." });
        }

        var user = new ApplicationUser
        {
            UserName = request.Email,
            Email = request.Email,
            CurrentPackage = package
        };

        // One transaction: the account and its User role are saved together or not at all.
        // UserManager uses this request's AppDbContext, so both saves run inside the transaction.
        // Leaving this method without CommitAsync (an error result or an exception) rolls everything back.
        await using var transaction = await _context.Database.BeginTransactionAsync();

        var result = await _userManager.CreateAsync(user, request.Password);

        if (!result.Succeeded)
        {
            // Only the Identity error codes, like DuplicateUserName or PasswordTooShort. Never the email or password.
            ActivityContext.SetDetails(HttpContext, "Rejected: " + string.Join(", ", result.Errors.Select(error => error.Code)));
            return BadRequest(result.Errors.Select(error => error.Description));
        }

        var role = await _userManager.AddToRoleAsync(user, "User");

        if (!role.Succeeded)
        {
            await transaction.RollbackAsync();
            // The tracked entities would still look saved after the rollback.
            _context.ChangeTracker.Clear();
            ActivityContext.SetDetails(HttpContext, "Failed: the User role could not be assigned; nothing was saved");
            return StatusCode(StatusCodes.Status500InternalServerError, "The account could not be created. Please try again.");
        }

        await transaction.CommitAsync();

        // The visitor is still anonymous. The new account is the target of the action.
        ActivityContext.SetTarget(HttpContext, ActivityTargets.User, user.Id);
        ActivityContext.SetDetails(HttpContext, $"Package {package}");

        return Created($"/api/auth/users/{user.Id}", new { id = user.Id, email = user.Email });
    }

    // Without useCookies: the answer is the bearer token JSON (accessToken, refreshToken), exactly as before.
    // With ?useCookies=true (the browser): the answer is 204 without a body, and the browser session cookie is set.
    // No token is sent then. SessionOriginGuard has already checked the Origin, so another site cannot log the
    // browser in (login CSRF).
    [HttpPost("login")]
    [LogActivity(ActivityActions.AuthLogin)]
    public async Task<IActionResult> Login(LoginRequest request)
    {
        if (UseCookiesQuery.Read(Request) is not { } useCookies)
        {
            return BadRequest("useCookies must be true or false.");
        }

        if (string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrWhiteSpace(request.Password))
        {
            return BadRequest("Email and password are required.");
        }

        _signInManager.AuthenticationScheme = useCookies ? IdentityConstants.ApplicationScheme : IdentityConstants.BearerScheme;

        // isPersistent: false. The session cookie has no expiry date, so the browser deletes it when it is closed.
        var result = await _signInManager.PasswordSignInAsync(request.Email, request.Password, isPersistent: false, lockoutOnFailure: false);

        if (!result.Succeeded)
        {
            // Logged as a failed anonymous login. The typed email and password are not saved.
            return Unauthorized();
        }

        // The password check proved who the user is, so the login is saved as their action.
        var user = await _userManager.FindByNameAsync(request.Email);

        if (user is not null)
        {
            var isAdmin = await _userManager.IsInRoleAsync(user, ActorRoles.Admin);
            ActivityContext.SetActor(HttpContext, user.Id, isAdmin ? ActorRoles.Admin : ActorRoles.User);
        }

        if (useCookies)
        {
            ActivityContext.SetDetails(HttpContext, "Browser session");
            Response.Headers.CacheControl = "no-store";
            return NoContent();
        }

        // The bearer handler has already written the token JSON.
        return new EmptyResult();
    }

    // Ends the browser session of THIS browser: the session cookie is deleted. Always 204, also without a session.
    //
    // The cookie is not stored on the server, so this cannot revoke a copy of it: a copied cookie keeps working until
    // it expires (8 hours after its last use) or until the security stamp changes (password change). Other browsers
    // and devices of the same user stay signed in, and bearer tokens are not affected.
    // [RequireFrontendOrigin]: another site cannot log the user out (SessionOriginGuard).
    [HttpPost("logout")]
    [LogActivity(ActivityActions.AuthLogout)]
    [RequireFrontendOrigin]
    public async Task<IActionResult> Logout()
    {
        if (User.Identity?.IsAuthenticated != true)
        {
            ActivityContext.SetDetails(HttpContext, "No active session");
        }

        await HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
        Response.Headers.CacheControl = "no-store";
        return NoContent();
    }

    [HttpGet("me")]
    [LogActivity(ActivityActions.AuthMe)]
    [Authorize]
    public async Task<IActionResult> Me()
    {
        var user = await _userManager.GetUserAsync(User);

        if (user is null)
        {
            return Unauthorized();
        }

        var roles = await _userManager.GetRolesAsync(user);

        return Ok(new { id = user.Id, email = user.Email, roles });
    }
}

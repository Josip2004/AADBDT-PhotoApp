using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using PhotoApp.Api.Models;

namespace PhotoApp.Api.Auth;

// Checks a browser session cookie against the database, at most every SessionValidationInterval (5 minutes).
//
// The work is done by Identity's own SecurityStampValidator, which this class only extends:
//   - the user was deleted                    -> rejected (the user is not found)
//   - the password was changed or reset       -> rejected (Identity changes the security stamp)
//   - otherwise                               -> accepted, and the cookie is rebuilt from the database, so a removed
//                                                Admin role (or a new one) takes effect at the next check
// Identity does NOT reject a locked account here: lockout does not change the security stamp. So one more check is
// added, the same one login and the external sign-in use: a locked account, or one that may not sign in, is rejected.
// A rejected cookie is deleted and the request continues as anonymous, so [Authorize] answers 401.
//
// Bearer tokens are not checked by this class (their handler has no such hook): a bearer token keeps working until it
// expires (1 hour), even after a password change, a lockout or a removed role. That is how it was before the session
// cookie was added; the browser uses the session cookie.
public class SessionStampValidator : SecurityStampValidator<ApplicationUser>
{
    public SessionStampValidator(
        IOptions<SecurityStampValidatorOptions> options,
        SignInManager<ApplicationUser> signInManager,
        ILoggerFactory loggerFactory)
        : base(options, signInManager, loggerFactory)
    {
    }

    // Returns the user when the session may continue, otherwise null (Identity then rejects the cookie).
    protected override async Task<ApplicationUser?> VerifySecurityStamp(ClaimsPrincipal? principal)
    {
        var user = await base.VerifySecurityStamp(principal);

        if (user is null)
        {
            return null;
        }

        if (await SignInManager.UserManager.IsLockedOutAsync(user) || !await SignInManager.CanSignInAsync(user))
        {
            return null;
        }

        return user;
    }
}

using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using PhotoApp.Api.Models;

namespace PhotoApp.Api.Auth;

public class SessionStampValidator : SecurityStampValidator<ApplicationUser>
{
    public SessionStampValidator(
        IOptions<SecurityStampValidatorOptions> options,
        SignInManager<ApplicationUser> signInManager,
        ILoggerFactory loggerFactory)
        : base(options, signInManager, loggerFactory)
    {
    }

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

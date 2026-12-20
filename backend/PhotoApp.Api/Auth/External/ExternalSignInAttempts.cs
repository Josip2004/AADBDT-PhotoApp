using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;

namespace PhotoApp.Api.Auth;

public static class ExternalSignInAttempts
{
    public const string CookieName = "PhotoApp.ExternalAttempt";

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    private const string PropertyKey = "photoapp.attempt";
    private const string CurrentMarker = "photoapp.attempt.current";

    public static async Task BeginAsync(HttpContext context, AuthenticationProperties properties)
    {
        await EndPreviousSignInAsync(context, deleteCookie: true);

        var attempt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        properties.Items[PropertyKey] = attempt;
        context.Response.Cookies.Append(CookieName, attempt, CookieOptions(context, DateTimeOffset.UtcNow + Lifetime));
    }

    public static bool IsCurrent(HttpContext context, AuthenticationProperties? properties)
    {
        if (context.Items.ContainsKey(CurrentMarker))
        {
            return true;
        }

        var expected = properties?.Items.TryGetValue(PropertyKey, out var value) == true ? value : null;
        var actual = context.Request.Cookies[CookieName];

        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(actual) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual)))
        {
            return false;
        }

        context.Items[CurrentMarker] = true;
        return true;
    }

    public static async Task EndAttemptAsync(HttpContext context, bool deleteCookie)
    {
        await EndPreviousSignInAsync(context, deleteCookie);
        context.Response.Cookies.Delete(CookieName, CookieOptions(context, expires: null));
    }

    private static async Task EndPreviousSignInAsync(HttpContext context, bool deleteCookie)
    {
        var current = await context.AuthenticateAsync(IdentityConstants.ExternalScheme);
        var signIn = current.Succeeded ? ExternalIdentityClaims.Read(current.Principal) : null;

        if (signIn is not null)
        {
            context.RequestServices.GetRequiredService<ExternalAuthStateStore>().Invalidate(signIn.StateId);
        }

        if (deleteCookie && context.Request.Cookies.ContainsKey(AuthenticationSetup.ExternalCookieName))
        {
            await context.SignOutAsync(IdentityConstants.ExternalScheme);
        }
    }

    private static CookieOptions CookieOptions(HttpContext context, DateTimeOffset? expires) => new()
    {
        Path = AuthenticationSetup.ExternalPathPrefix,
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure = context.Request.IsHttps,
        IsEssential = true,
        Expires = expires,
    };
}

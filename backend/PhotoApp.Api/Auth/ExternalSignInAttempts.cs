using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;

namespace PhotoApp.Api.Auth;

// Binds every provider callback to the browser's latest external sign-in attempt, and ends the previous sign-in of
// that browser when a new one begins.
//
// An attempt starts at GET {provider}/start (BeginAsync):
//   1. The browser's current external cookie, if it is valid, names a server state: that state is invalidated
//      (ExternalAuthStateStore.Invalidate) and the cookie is deleted. A copied cookie can therefore never be used again
//      once its browser starts a new sign-in.
//   2. A new random attempt value is stored twice: in the OAuth state (AuthenticationProperties, encrypted and signed by
//      the authentication handler, so nobody can change it) and in the HttpOnly cookie PhotoApp.ExternalAttempt.
// A provider callback belongs to the current attempt only if both values are present and equal (IsCurrent). Only then
// may it change anything:
//   - success: the state of the browser's current external cookie (if any) is invalidated before the new cookie
//     replaces it, and the attempt cookie is deleted (one callback per attempt);
//   - failure or cancellation: the state of the browser's current external cookie is invalidated, that cookie and
//     the attempt cookie are deleted.
// Any other callback (forged state, an older attempt of this browser, a replay after the attempt ended, another
// browser's callback) is stale: it ends as externalLogin=failed and touches no state and no cookie, so it can never
// end a newer sign-in.
//
// Which state is invalidated is decided only by the external cookie the browser sends, which the server encrypted
// itself; a state ID is never taken from a query, a form or a request body.
// Semantics: one external sign-in per browser at a time; the latest start wins.
public static class ExternalSignInAttempts
{
    public const string CookieName = "PhotoApp.ExternalAttempt";

    // As long as the authentication handler accepts a callback (RemoteAuthenticationTimeout, 15 minutes by default).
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

    // True only for a callback of the browser's current attempt. Once established for a request, it stays true for that
    // request (a failure after the check, in the same callback, is still the current attempt's failure).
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

    // Called by a callback of the current attempt: the attempt is over, and the browser's previous sign-in with it.
    // deleteCookie: false when the callback succeeded, because the handler then writes the new external cookie.
    public static async Task EndAttemptAsync(HttpContext context, bool deleteCookie)
    {
        await EndPreviousSignInAsync(context, deleteCookie);
        context.Response.Cookies.Delete(CookieName, CookieOptions(context, expires: null));
    }

    private static async Task EndPreviousSignInAsync(HttpContext context, bool deleteCookie)
    {
        // Validated by the cookie handler: forged, tampered or expired cookies give no principal and name no state.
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
        // Sent with the provider's redirect back (a top-level navigation), not with cross-site POSTs.
        SameSite = SameSiteMode.Lax,
        Secure = context.Request.IsHttps,
        IsEssential = true,
        Expires = expires,
    };
}

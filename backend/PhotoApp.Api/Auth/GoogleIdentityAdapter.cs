using Microsoft.AspNetCore.Authentication.OAuth;

namespace PhotoApp.Api.Auth;

// Adapter pattern: a concrete adapter.
// Adaptee: Google's OpenID Connect userinfo document, which the Google handler has already fetched
// (context.User), for example { "sub": "1098...", "email": "a@gmail.com", "email_verified": true, "name": "A" }.
// It needs no extra request: everything is in that one document.
public class GoogleIdentityAdapter : IExternalIdentityAdapter
{
    public string Provider => ExternalProviderNames.Google;

    public Task<ExternalIdentity> GetIdentityAsync(OAuthCreatingTicketContext context)
    {
        var user = context.User;

        // "sub" is Google's stable, never reused account ID. The email can change; "sub" does not.
        var subject = ExternalIdentityValues.GetString(user, "sub");

        if (!ExternalIdentityValues.IsValidKey(subject))
        {
            throw new ExternalIdentityException("Google did not return a valid account ID.");
        }

        var email = ExternalIdentityValues.CleanEmail(ExternalIdentityValues.GetString(user, "email"));
        var verified = email is not null && ExternalIdentityValues.IsTrue(user, "email_verified");

        return Task.FromResult(new ExternalIdentity(
            Provider,
            subject!,
            email,
            verified,
            ExternalIdentityValues.CleanDisplayName(ExternalIdentityValues.GetString(user, "name"))));
    }
}

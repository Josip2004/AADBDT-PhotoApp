using Microsoft.AspNetCore.Authentication.OAuth;

namespace PhotoApp.Api.Auth;

public class GoogleIdentityAdapter : IExternalIdentityAdapter
{
    public string Provider => ExternalProviderNames.Google;

    public Task<ExternalIdentity> GetIdentityAsync(OAuthCreatingTicketContext context)
    {
        var user = context.User;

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

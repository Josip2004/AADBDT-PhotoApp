using System.Security.Claims;

namespace PhotoApp.Api.Auth;

// How an ExternalIdentity is kept in the temporary external sign-in cookie between the provider's callback
// and the React app's completion request.
//
// Only these claim types are written, all with the "photoapp:external:" prefix. They are deliberately NOT
// the application's own types (NameIdentifier, Name, Role, Email), so a provider identity can never be
// mistaken for a signed-in PhotoApp user or carry a role. Every claim the provider handler might have
// added is removed first. Read refuses a principal with any other claim.
public static class ExternalIdentityClaims
{
    private const string Prefix = "photoapp:external:";
    public const string ProviderType = Prefix + "provider";
    public const string KeyType = Prefix + "key";
    public const string EmailType = Prefix + "email";
    public const string EmailVerifiedType = Prefix + "email_verified";
    public const string DisplayNameType = Prefix + "display_name";
    public const string StateType = Prefix + "state";

    private static readonly HashSet<string> KnownTypes = [ProviderType, KeyType, EmailType, EmailVerifiedType, DisplayNameType, StateType];

    public static void Replace(ClaimsIdentity target, ExternalIdentity identity, string stateId)
    {
        foreach (var claim in target.Claims.ToList())
        {
            target.RemoveClaim(claim);
        }

        target.AddClaim(new Claim(ProviderType, identity.Provider));
        target.AddClaim(new Claim(KeyType, identity.ProviderKey));
        target.AddClaim(new Claim(EmailVerifiedType, identity.EmailVerified ? "true" : "false"));
        target.AddClaim(new Claim(StateType, stateId));

        if (identity.Email is not null)
        {
            target.AddClaim(new Claim(EmailType, identity.Email));
        }

        if (identity.DisplayName is not null)
        {
            target.AddClaim(new Claim(DisplayNameType, identity.DisplayName));
        }
    }

    // The identity and its single-use state ID, or null when anything is missing, repeated or unexpected.
    public static ExternalSignInState? Read(ClaimsPrincipal? principal)
    {
        if (principal?.Identities.Count() != 1)
        {
            return null;
        }

        var claims = principal.Claims.ToList();

        if (claims.Any(claim => !KnownTypes.Contains(claim.Type)) || claims.GroupBy(claim => claim.Type).Any(group => group.Count() > 1))
        {
            return null;
        }

        string? Value(string type) => claims.FirstOrDefault(claim => claim.Type == type)?.Value;

        var provider = Value(ProviderType);
        var key = Value(KeyType);
        var verified = Value(EmailVerifiedType);
        var stateId = Value(StateType);
        var rawEmail = Value(EmailType);
        var email = ExternalIdentityValues.CleanEmail(rawEmail);

        if (provider is null || !ExternalProviderNames.All.Contains(provider)
            || !ExternalIdentityValues.IsValidKey(key)
            || verified is not ("true" or "false")
            || !ExternalAuthStateStore.IsWellFormed(stateId)
            || (rawEmail is not null && email is null))
        {
            return null;
        }

        var identity = new ExternalIdentity(provider, key!, email, email is not null && verified == "true", Value(DisplayNameType));
        return new ExternalSignInState(identity, stateId!);
    }
}

public sealed record ExternalSignInState(ExternalIdentity Identity, string StateId);

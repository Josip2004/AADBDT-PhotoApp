using Microsoft.AspNetCore.Authentication.OAuth;

namespace PhotoApp.Api.Auth;

// Adapter pattern: the client. It knows only the target interface IExternalIdentityAdapter and the common
// model ExternalIdentity. It picks the adapter for the provider that just signed the user in (the scheme
// name), asks it for the identity and checks the adapter's contract. It never sees Google's or GitHub's
// formats, so a new provider needs a new adapter and a registration, but no change here.
public class ExternalIdentityReader
{
    private readonly IReadOnlyList<IExternalIdentityAdapter> _adapters;

    public ExternalIdentityReader(IEnumerable<IExternalIdentityAdapter> adapters)
    {
        _adapters = adapters.ToList();
    }

    public async Task<ExternalIdentity> ReadAsync(OAuthCreatingTicketContext context)
    {
        var provider = context.Scheme.Name;
        var adapter = _adapters.FirstOrDefault(candidate => candidate.Provider == provider)
            ?? throw new ExternalIdentityException($"No identity adapter is registered for {provider}.");

        var identity = await adapter.GetIdentityAsync(context);

        if (identity.Provider != provider || !ExternalIdentityValues.IsValidKey(identity.ProviderKey))
        {
            throw new ExternalIdentityException($"The {provider} adapter returned an invalid identity.");
        }

        // A missing email can never count as verified, whatever an adapter says.
        return identity.Email is null && identity.EmailVerified ? identity with { EmailVerified = false } : identity;
    }
}

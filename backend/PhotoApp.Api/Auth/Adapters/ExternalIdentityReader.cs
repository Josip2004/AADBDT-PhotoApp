using Microsoft.AspNetCore.Authentication.OAuth;

namespace PhotoApp.Api.Auth;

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

        return identity.Email is null && identity.EmailVerified ? identity with { EmailVerified = false } : identity;
    }
}

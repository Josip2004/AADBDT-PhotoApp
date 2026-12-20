using Microsoft.AspNetCore.Authentication.OAuth;

namespace PhotoApp.Api.Auth;

public interface IExternalIdentityAdapter
{
    string Provider { get; }

    Task<ExternalIdentity> GetIdentityAsync(OAuthCreatingTicketContext context);
}

public class ExternalIdentityException(string message) : Exception(message);

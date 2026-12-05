using Microsoft.AspNetCore.Authentication.OAuth;

namespace PhotoApp.Api.Auth;

// Adapter pattern: the target interface. ExternalIdentityReader (the client) asks every provider
// the same question in the same way, and gets the same answer type back.
//
// The context is what ASP.NET Core gives us right after the code was exchanged for an access token:
// the provider's user information (if the handler fetched it), the access token and the backchannel
// HttpClient for further provider requests. The token must only be used for those requests.
//
// Contract for every implementation:
//   - return a non-empty, stable ProviderKey, or throw ExternalIdentityException
//   - never report an email as verified unless the provider says so; use Email = null when unknown
//   - never log or keep the access token or the raw provider response
public interface IExternalIdentityAdapter
{
    string Provider { get; }

    Task<ExternalIdentity> GetIdentityAsync(OAuthCreatingTicketContext context);
}

// The provider's answer cannot be used: a missing or malformed user ID, or a failed required request.
// The message is short text written by the application, never provider data.
public class ExternalIdentityException(string message) : Exception(message);

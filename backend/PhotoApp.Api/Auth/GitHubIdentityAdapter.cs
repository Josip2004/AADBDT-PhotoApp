using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OAuth;

namespace PhotoApp.Api.Auth;

// Adapter pattern: a concrete adapter.
// Adaptee: GitHub's REST API. Unlike Google, GitHub's OAuth gives us nothing but an access token, so this
// adapter asks two more questions through the handler's backchannel HttpClient:
//   GET https://api.github.com/user          { "id": 583231, "login": "octocat", "name": "The Octocat", ... }
//   GET https://api.github.com/user/emails   [ { "email": "...", "primary": true, "verified": true, ... }, ... ]
// The numeric "id" never changes; "login" (the user name) can be renamed, so it is never used as the key.
// /user/emails also returns private addresses (scope user:email), so a private but verified email works.
public class GitHubIdentityAdapter : IExternalIdentityAdapter
{
    public const string UserEndpoint = "https://api.github.com/user";
    public const string EmailsEndpoint = "https://api.github.com/user/emails";

    private readonly ILogger<GitHubIdentityAdapter> _logger;

    public GitHubIdentityAdapter(ILogger<GitHubIdentityAdapter> logger)
    {
        _logger = logger;
    }

    public string Provider => ExternalProviderNames.GitHub;

    public async Task<ExternalIdentity> GetIdentityAsync(OAuthCreatingTicketContext context)
    {
        var cancellationToken = context.HttpContext.RequestAborted;

        // Without the account ID there is no identity at all, so a failure here ends the sign-in.
        using var user = await GetJsonAsync(context, UserEndpoint, cancellationToken)
            ?? throw new ExternalIdentityException("GitHub did not return the account.");

        var root = user.RootElement;

        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("id", out var idElement)
            || idElement.ValueKind != JsonValueKind.Number
            || !idElement.TryGetInt64(out var id)
            || id <= 0)
        {
            throw new ExternalIdentityException("GitHub did not return a valid account ID.");
        }

        var displayName = ExternalIdentityValues.CleanDisplayName(
            ExternalIdentityValues.GetString(root, "name") ?? ExternalIdentityValues.GetString(root, "login"));

        // The email is optional for a returning user, so a failure here only means "no email known".
        var (email, verified) = await GetPrimaryEmailAsync(context, cancellationToken);

        return new ExternalIdentity(Provider, id.ToString(System.Globalization.CultureInfo.InvariantCulture), email, verified, displayName);
    }

    // The primary address and whether GitHub has verified it. (null, false) when it cannot be read.
    private async Task<(string? Email, bool Verified)> GetPrimaryEmailAsync(OAuthCreatingTicketContext context, CancellationToken cancellationToken)
    {
        using var emails = await GetJsonAsync(context, EmailsEndpoint, cancellationToken);

        if (emails is null || emails.RootElement.ValueKind != JsonValueKind.Array)
        {
            return (null, false);
        }

        foreach (var entry in emails.RootElement.EnumerateArray())
        {
            if (!ExternalIdentityValues.IsTrue(entry, "primary"))
            {
                continue;
            }

            var email = ExternalIdentityValues.CleanEmail(ExternalIdentityValues.GetString(entry, "email"));
            return (email, email is not null && ExternalIdentityValues.IsTrue(entry, "verified"));
        }

        return (null, false);
    }

    // The parsed JSON, or null on any HTTP or JSON problem. Only the status code is logged, never the body or the token.
    private async Task<JsonDocument?> GetJsonAsync(OAuthCreatingTicketContext context, string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.AccessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

        try
        {
            using var response = await context.Backchannel.SendAsync(request, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("GitHub request {Endpoint} failed with status {StatusCode}.", url, (int)response.StatusCode);
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            _logger.LogWarning("GitHub request {Endpoint} returned a response that is not valid JSON.", url);
            return null;
        }
        catch (HttpRequestException exception)
        {
            _logger.LogWarning("GitHub request {Endpoint} failed: {Reason}.", url, exception.HttpRequestError);
            return null;
        }
    }
}

using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OAuth;

namespace PhotoApp.Api.Auth;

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

        var (email, verified) = await GetPrimaryEmailAsync(context, cancellationToken);

        return new ExternalIdentity(Provider, id.ToString(System.Globalization.CultureInfo.InvariantCulture), email, verified, displayName);
    }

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

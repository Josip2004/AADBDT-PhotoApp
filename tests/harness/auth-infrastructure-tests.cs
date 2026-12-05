#:sdk Microsoft.NET.Sdk.Web
#:project ../../backend/PhotoApp.Api/PhotoApp.Api.csproj
#:property NoWarn=NU1903
#:property PublishAot=false

// Steps 9A.2-9A.4: authentication infrastructure and the external sign-in endpoints up to (not including) the database. Uses the API's real AuthenticationSetup.AddPhotoAppAuthentication
// and its real controllers, in memory only:
//   - no database (no DbContext is registered), no files (ephemeral Data Protection keys),
//   - no network: Google and GitHub get FAKE credentials, and every request a provider handler would send
//     to Google or GitHub goes to a blocking handler that answers 400 without leaving the process,
//   - the configuration is built here from scratch, so no user secrets, appsettings or .env are read.
// Started by tests/scripts/run-tests.sh (suite "auth-harness"):  dotnet run --file auth-infrastructure-tests.cs
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Activity;
using PhotoApp.Api.Auth;
using PhotoApp.Api.Data;
using PhotoApp.Api.Models;
using PhotoApp.Api.Subscription;
using PhotoApp.Api.Controllers;

const string Frontend = "http://localhost:5173";
const string GoogleId = "harness-fake-client.apps.googleusercontent.com";
const string GitHubId = "HarnessFakeGitHubClientId";
const string FakeSecret = "harness-fake-secret-not-real";
const string Bearer = "Identity.Bearer";
const string External = "Identity.External";
const string Session = "Identity.Application";
const string BearerOrSession = "PhotoApp.BearerOrSession";
const string TwoFactorRememberMe = "Identity.TwoFactorRememberMe";

int pass = 0, fail = 0;
void Check(string name, bool ok, string detail = "") { if (ok) pass++; else fail++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(!ok && detail != "" ? "  -> " + detail : "")}"); }
void Section(string name) => Console.WriteLine($"\n== {name}");

Dictionary<string, string?> Settings(string? enabled, string? googleId = null, string? googleSecret = null, string? gitHubId = null, string? gitHubSecret = null)
{
    var settings = new Dictionary<string, string?>();
    if (enabled is not null) settings["ExternalAuth:Enabled"] = enabled;
    if (googleId is not null) settings["Authentication:Google:ClientId"] = googleId;
    if (googleSecret is not null) settings["Authentication:Google:ClientSecret"] = googleSecret;
    if (gitHubId is not null) settings["Authentication:GitHub:ClientId"] = gitHubId;
    if (gitHubSecret is not null) settings["Authentication:GitHub:ClientSecret"] = gitHubSecret;
    return settings;
}

// A separate service provider per case, only to read what was registered.
#pragma warning disable ASP0000
(ExternalAuthProviders providers, ServiceProvider services) Setup(Dictionary<string, string?> settings)
{
    var services = new ServiceCollection();
    services.AddLogging();
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    var providers = services.AddPhotoAppAuthentication(configuration, Frontend);
    return (providers, services.BuildServiceProvider());
}
#pragma warning restore ASP0000

async Task<string[]> SchemeNames(ServiceProvider services) =>
    (await services.GetRequiredService<IAuthenticationSchemeProvider>().GetAllSchemesAsync()).Select(s => s.Name).Order().ToArray();

string Names(IEnumerable<string> names) => string.Join(",", names);

// =====================================================================================
Section("Provider enablement rules");
var allValid = Settings("true", GoogleId, FakeSecret, GitHubId, FakeSecret);

var cases = new (string name, Dictionary<string, string?> settings, string expected)[]
{
    ("no configuration at all: nothing enabled", Settings(null), ""),
    ("ExternalAuth:Enabled missing, valid credentials: nothing enabled (fail closed)", Settings(null, GoogleId, FakeSecret, GitHubId, FakeSecret), ""),
    ("ExternalAuth:Enabled=false, valid credentials: nothing enabled", Settings("false", GoogleId, FakeSecret, GitHubId, FakeSecret), ""),
    ("enabled, no credentials: nothing enabled", Settings("true"), ""),
    ("enabled, client IDs without secrets: nothing enabled", Settings("true", GoogleId, null, GitHubId, null), ""),
    ("enabled, secrets without client IDs: nothing enabled", Settings("true", null, FakeSecret, null, FakeSecret), ""),
    ("enabled, whitespace-only values: nothing enabled", Settings("true", "   ", "  ", " ", "\t"), ""),
    ("enabled, values with spaces inside: nothing enabled", Settings("true", "abc def.apps.googleusercontent.com", FakeSecret, GitHubId, "secret with space"), ""),
    ("enabled, a control character in a secret: nothing enabled", Settings("true", GoogleId, "bad\u0001secret", GitHubId, "bad\u007fsecret"), ""),
    ("enabled, a 300-character secret: nothing enabled", Settings("true", GoogleId, new string('x', 300), GitHubId, new string('y', 300)), ""),
    ("enabled, Google client ID that is not a Google client ID: only GitHub", Settings("true", "not-a-google-id", FakeSecret, GitHubId, FakeSecret), "GitHub"),
    ("enabled, only GitHub configured: only GitHub", Settings("true", null, null, GitHubId, FakeSecret), "GitHub"),
    ("enabled, only Google configured: only Google", Settings("true", GoogleId, FakeSecret), "Google"),
    ("enabled, surrounding spaces are trimmed: both", Settings("true", $"  {GoogleId} ", $" {FakeSecret} ", $" {GitHubId}", $"{FakeSecret}  "), "Google,GitHub"),
    ("enabled, both configured: Google and GitHub", allValid, "Google,GitHub"),
};

foreach (var (name, settings, expected) in cases)
{
    var (providers, services) = Setup(settings);
    var schemes = await SchemeNames(services);
    var expectedSchemes = new[] { Bearer, External, Session, BearerOrSession, TwoFactorRememberMe }.Concat(expected == "" ? [] : expected.Split(',')).Order().ToArray();
    Check(name, Names(providers.Enabled) == expected && schemes.SequenceEqual(expectedSchemes),
        $"enabled=[{Names(providers.Enabled)}] schemes=[{Names(schemes)}]");

    // The startup messages are written to the log. They must never contain the configured values.
    var secretValues = settings.Values.Where(v => !string.IsNullOrWhiteSpace(v) && v != "true" && v != "false").Select(v => v!.Trim());
    var leaked = providers.StartupMessages.Any(m => secretValues.Any(v => m.Contains(v, StringComparison.Ordinal)));
    if (leaked) Check($"{name}: startup messages contain no client ID or secret", false, Names(providers.StartupMessages));
}
Check("startup messages never contain configured client IDs or secrets (all cases above)", true);

var (disabledProviders, _) = Setup(Settings("false", GoogleId, FakeSecret, GitHubId, FakeSecret));
Check("the disabled message says why nothing is registered", disabledProviders.StartupMessages.Count == 1 && disabledProviders.StartupMessages[0].Contains("disabled"));
var (missingProviders, _) = Setup(Settings("true"));
Check("a message names each provider that was not enabled and why",
    missingProviders.StartupMessages.Count == 2 && missingProviders.StartupMessages.All(m => m.Contains("not enabled") && m.Contains("missing")), Names(missingProviders.StartupMessages));

var invalidSwitch = false;
try { Setup(Settings("yes", GoogleId, FakeSecret, GitHubId, FakeSecret)); } catch (InvalidOperationException) { invalidSwitch = true; }
Check("ExternalAuth:Enabled=yes (not a boolean) stops startup instead of guessing", invalidSwitch);

// =====================================================================================
Section("Default schemes: bearer token or browser session, chosen per request");
var (_, fullServices) = Setup(allValid);
var schemeProvider = fullServices.GetRequiredService<IAuthenticationSchemeProvider>();
Check("default authenticate scheme is the bearer-or-session policy scheme", (await schemeProvider.GetDefaultAuthenticateSchemeAsync())?.Name == BearerOrSession);
Check("default challenge scheme is the policy scheme (no redirects to Google or GitHub)", (await schemeProvider.GetDefaultChallengeSchemeAsync())?.Name == BearerOrSession);
Check("default forbid scheme is the policy scheme", (await schemeProvider.GetDefaultForbidSchemeAsync())?.Name == BearerOrSession);
Check("default sign-in scheme is the bearer scheme, as before", (await schemeProvider.GetDefaultSignInSchemeAsync())?.Name == Bearer);
var policyOptions = fullServices.GetRequiredService<IOptionsMonitor<PolicySchemeOptions>>().Get(BearerOrSession);
HttpContext RequestWith(string? authorization, string? cookie)
{
    var context = new DefaultHttpContext();
    if (authorization is not null) context.Request.Headers.Authorization = authorization;
    if (cookie is not null) context.Request.Headers.Cookie = cookie;
    return context;
}
Check("selector: an Authorization header chooses the bearer scheme, also when the session cookie is sent",
    policyOptions.ForwardDefaultSelector?.Invoke(RequestWith("Bearer x", "PhotoApp.Session=y")) == Bearer);
Check("selector: an invalid or non-bearer Authorization header still chooses the bearer scheme (no cookie fallback)",
    policyOptions.ForwardDefaultSelector?.Invoke(RequestWith("Basic eDp5", "PhotoApp.Session=y")) == Bearer
    && policyOptions.ForwardDefaultSelector?.Invoke(RequestWith("not-a-scheme", null)) == Bearer);
Check("a missing login is always challenged by the bearer scheme (401 with WWW-Authenticate: Bearer, as before)", policyOptions.ForwardChallenge == Bearer);
Check("selector: no Authorization header chooses the session cookie", policyOptions.ForwardDefaultSelector?.Invoke(RequestWith(null, "PhotoApp.Session=y")) == Session
    && policyOptions.ForwardDefaultSelector?.Invoke(RequestWith(null, null)) == Session);

// =====================================================================================
Section("Browser session cookie options (Identity application cookie)");
var sessionOptions = fullServices.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(Session);
Check("session cookie name is PhotoApp.Session", sessionOptions.Cookie.Name == "PhotoApp.Session");
Check("session cookie path is / and it is host-only (no Domain)", sessionOptions.Cookie.Path == "/" && sessionOptions.Cookie.Domain is null);
Check("session cookie is HttpOnly", sessionOptions.Cookie.HttpOnly);
Check("session cookie is SameSite=Strict", sessionOptions.Cookie.SameSite == SameSiteMode.Strict);
Check("session ticket lifetime is 8 hours, sliding", sessionOptions.ExpireTimeSpan == TimeSpan.FromHours(8) && sessionOptions.SlidingExpiration);
Check("without a known environment the session cookie is always Secure", sessionOptions.Cookie.SecurePolicy == CookieSecurePolicy.Always);
Check("the session cookie validates its principal (security stamp and account checks)", sessionOptions.Events.OnValidatePrincipal is not null);
Check("the session cookie answers 401 and 403 itself (no redirect handlers left at their defaults)",
    sessionOptions.Events.OnRedirectToLogin is not null && sessionOptions.Events.OnRedirectToAccessDenied is not null);
// A separate service provider per environment, only to read the registered options (like Setup above).
#pragma warning disable ASP0000
CookieSecurePolicy SecurePolicyIn(string environment)
{
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<IHostEnvironment>(new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = environment });
    services.AddPhotoAppAuthentication(new ConfigurationBuilder().AddInMemoryCollection(allValid).Build(), Frontend);
    using var provider = services.BuildServiceProvider();
    return provider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(Session).Cookie.SecurePolicy;
}
#pragma warning restore ASP0000
Check("Development: Secure on HTTPS requests (SameAsRequest), so http://localhost works", SecurePolicyIn("Development") == CookieSecurePolicy.SameAsRequest);
Check("Production and Staging: always Secure", SecurePolicyIn("Production") == CookieSecurePolicy.Always && SecurePolicyIn("Staging") == CookieSecurePolicy.Always);
Check("the external cookie keeps its own settings (path, Lax, SameAsRequest)",
    fullServices.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(External) is { Cookie.Path: "/api/auth/external", Cookie.SameSite: SameSiteMode.Lax });
Check("the two-factor remember-me scheme (only needed by Identity's rejection sign-out) is never a default and never selected",
    (await schemeProvider.GetDefaultAuthenticateSchemeAsync())?.Name != TwoFactorRememberMe
    && policyOptions.ForwardDefaultSelector?.Invoke(RequestWith(null, "PhotoApp.TwoFactorRememberMe=x")) == Session);
Check("security stamp validation interval is 5 minutes", fullServices.GetRequiredService<IOptions<SecurityStampValidatorOptions>>().Value.ValidationInterval == TimeSpan.FromMinutes(5));
Check("the session validator (Identity's SecurityStampValidator plus the lockout check) is registered",
    fullServices.GetService<IServiceProviderIsService>()?.IsService(typeof(SessionStampValidator)) == true
    && typeof(SessionStampValidator).BaseType == typeof(SecurityStampValidator<ApplicationUser>));

// =====================================================================================
Section("External cookie and provider options");
var cookie = fullServices.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(External);
Check("cookie name is PhotoApp.External", cookie.Cookie.Name == "PhotoApp.External");
Check("cookie is limited to /api/auth/external", cookie.Cookie.Path == "/api/auth/external");
Check("cookie is HttpOnly", cookie.Cookie.HttpOnly);
Check("cookie is SameSite=Lax", cookie.Cookie.SameSite == SameSiteMode.Lax);
Check("cookie is Secure on HTTPS requests", cookie.Cookie.SecurePolicy == CookieSecurePolicy.SameAsRequest);
Check("cookie ticket lifetime is 10 minutes, not sliding", cookie.ExpireTimeSpan == TimeSpan.FromMinutes(10) && !cookie.SlidingExpiration);

var google = fullServices.GetRequiredService<IOptionsMonitor<GoogleOptions>>().Get("Google");
var gitHub = fullServices.GetRequiredService<IOptionsMonitor<OAuthOptions>>().Get("GitHub");
foreach (var (label, options, callback) in new (string, OAuthOptions, string)[] { ("Google", google, "/api/auth/external/signin-google"), ("GitHub", gitHub, "/api/auth/external/signin-github") })
{
    Check($"{label}: PKCE is on", options.UsePkce);
    Check($"{label}: provider tokens are not saved", !options.SaveTokens);
    Check($"{label}: result goes into the external cookie, not a bearer token", options.SignInScheme == External);
    Check($"{label}: callback path is {callback}", options.CallbackPath == callback);
}
Check("Google: scopes are openid, profile and email", google.Scope.Order().SequenceEqual(new[] { "email", "openid", "profile" }));
Check("GitHub: HTTPS GitHub endpoints", gitHub.AuthorizationEndpoint == "https://github.com/login/oauth/authorize"
    && gitHub.TokenEndpoint == "https://github.com/login/oauth/access_token" && gitHub.UserInformationEndpoint == "https://api.github.com/user");
Check("GitHub: only the user:email scope", gitHub.Scope.SequenceEqual(new[] { "user:email" }), Names(gitHub.Scope));

// =====================================================================================
Section("Frontend origin");
string? ReadOrigin(string? value)
{
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Frontend:Origin"] = value }).Build();
    try { return FrontendOrigin.Read(configuration); } catch (InvalidOperationException) { return null; }
}
Check("missing origin uses http://localhost:5173, as before", ReadOrigin(null) == "http://localhost:5173");
Check("a trailing slash is removed", ReadOrigin("http://localhost:5173/") == "http://localhost:5173");
foreach (var bad in new[] { "*", "http://*.example.com", "localhost:5173", "ftp://localhost", "http://localhost:5173/app", "http://localhost:5173/?x=1", "http://user@localhost:5173", "null" })
{
    Check($"origin \"{bad}\" is refused at startup", ReadOrigin(bad) is null);
}

// =====================================================================================
// Step 9A.3: the Adapter pattern and the single-use state, offline. Fake provider answers only.
const string FakeAccessToken = "fake-access-token-not-real";

OAuthCreatingTicketContext TicketContext(string scheme, string userJson, HttpMessageHandler handler)
{
    var handlerType = scheme == "Google" ? typeof(GoogleHandler) : typeof(OAuthHandler<OAuthOptions>);
    var tokens = OAuthTokenResponse.Success(JsonDocument.Parse($"{{\"access_token\":\"{FakeAccessToken}\",\"token_type\":\"Bearer\"}}"));
    return new OAuthCreatingTicketContext(new ClaimsPrincipal(new ClaimsIdentity(scheme)), new AuthenticationProperties(), new DefaultHttpContext(),
        new AuthenticationScheme(scheme, scheme, handlerType), scheme == "Google" ? new GoogleOptions() : new OAuthOptions(),
        new HttpClient(handler), tokens, JsonDocument.Parse(userJson).RootElement);
}

async Task<(ExternalIdentity? Identity, string Error)> Adapt(IExternalIdentityAdapter adapter, string scheme, string userJson, HttpMessageHandler handler)
{
    try { return (await adapter.GetIdentityAsync(TicketContext(scheme, userJson, handler)), ""); }
    catch (ExternalIdentityException error) { return (null, error.Message); }
}

string Show(ExternalIdentity? i) => i is null ? "null" : $"{i.Provider}|{i.ProviderKey}|{i.Email ?? "-"}|{i.EmailVerified}|{i.DisplayName ?? "-"}";

Section("Adapter: GoogleIdentityAdapter (adaptee: Google userinfo JSON)");
var googleAdapter = new GoogleIdentityAdapter();
var noNetwork = new FakeProvider();
async Task GoogleCase(string name, string json, string expected)
{
    var (identity, error) = await Adapt(googleAdapter, "Google", json, noNetwork);
    Check(name, (identity is null ? "error" : Show(identity)) == expected, identity is null ? error : Show(identity));
}
await GoogleCase("valid identity: stable sub, verified email, name", """{"sub":"109876543210","email":"ana@gmail.com","email_verified":true,"name":"Ana"}""", "Google|109876543210|ana@gmail.com|True|Ana");
await GoogleCase("email_verified false: not verified", """{"sub":"1","email":"ana@gmail.com","email_verified":false}""", "Google|1|ana@gmail.com|False|-");
await GoogleCase("email_verified as the string \"true\": not verified", """{"sub":"1","email":"ana@gmail.com","email_verified":"true"}""", "Google|1|ana@gmail.com|False|-");
await GoogleCase("email_verified missing: not verified", """{"sub":"1","email":"ana@gmail.com"}""", "Google|1|ana@gmail.com|False|-");
await GoogleCase("email missing but email_verified true: no email, not verified", """{"sub":"1","email_verified":true}""", "Google|1|-|False|-");
await GoogleCase("malformed email: treated as missing", """{"sub":"1","email":"not-an-email","email_verified":true}""", "Google|1|-|False|-");
await GoogleCase("email with a space: treated as missing", """{"sub":"1","email":"a b@gmail.com","email_verified":true}""", "Google|1|-|False|-");
await GoogleCase("email as a number: treated as missing", """{"sub":"1","email":42,"email_verified":true}""", "Google|1|-|False|-");
await GoogleCase("control characters removed from the display name", "{\"sub\":\"1\",\"name\":\"An\\u0000a\\n\"}", "Google|1|-|False|Ana");
await GoogleCase("missing sub: refused", """{"email":"ana@gmail.com","email_verified":true}""", "error");
await GoogleCase("empty sub: refused", """{"sub":"","email":"ana@gmail.com"}""", "error");
await GoogleCase("sub as a number: refused", """{"sub":1098,"email":"ana@gmail.com"}""", "error");
await GoogleCase("sub with a space: refused", """{"sub":"10 98"}""", "error");
await GoogleCase("sub longer than 255 characters: refused", $$"""{"sub":"{{new string('9', 256)}}"}""", "error");
await GoogleCase("userinfo that is not an object: refused", """["sub","1"]""", "error");
await GoogleCase("empty userinfo: refused", "{}", "error");
var longName = (await Adapt(googleAdapter, "Google", $$"""{"sub":"1","name":"{{new string('n', 300)}}"}""", noNetwork)).Identity;
Check("display name shortened to 100 characters", longName?.DisplayName?.Length == 100);
Check("the Google adapter sends no request (everything is in the userinfo document)", noNetwork.Requests.Count == 0);

Section("Adapter: GitHubIdentityAdapter (adaptee: GitHub REST API /user and /user/emails)");
var gitHubLogs = new ListLogger<GitHubIdentityAdapter>();
var gitHubAdapter = new GitHubIdentityAdapter(gitHubLogs);
const string GitHubUser = """{"id":583231,"login":"octocat","name":"The Octocat","email":null}""";
const string GitHubEmails = """[{"email":"old@example.com","primary":false,"verified":true,"visibility":null},{"email":"octo@example.com","primary":true,"verified":true,"visibility":"private"}]""";
async Task<(ExternalIdentity? Identity, string Error, FakeProvider Provider)> GitHub(object user, object emails)
{
    var provider = new FakeProvider();
    provider.Answer(GitHubIdentityAdapter.UserEndpoint, user);
    provider.Answer(GitHubIdentityAdapter.EmailsEndpoint, emails);
    var (identity, error) = await Adapt(gitHubAdapter, "GitHub", "{}", provider);
    return (identity, error, provider);
}
async Task GitHubCase(string name, object user, object emails, string expected)
{
    var (identity, error, _) = await GitHub(user, emails);
    Check(name, (identity is null ? "error" : Show(identity)) == expected, identity is null ? error : Show(identity));
}
var (validGitHub, _, gitHubProvider) = await GitHub(GitHubUser, GitHubEmails);
Check("valid identity: numeric id as the key, primary verified email (private), name", Show(validGitHub) == "GitHub|583231|octo@example.com|True|The Octocat", Show(validGitHub));
Check("the key is the numeric id, never the changeable login", validGitHub?.ProviderKey == "583231" && validGitHub.ProviderKey != "octocat");
Check("exactly two requests: /user and /user/emails, both to api.github.com over HTTPS",
    gitHubProvider.Requests.Select(r => r.Uri).SequenceEqual(new[] { GitHubIdentityAdapter.UserEndpoint, GitHubIdentityAdapter.EmailsEndpoint }), string.Join(" ", gitHubProvider.Requests.Select(r => r.Uri)));
Check("both requests carry the access token as a Bearer header and the GitHub JSON media type",
    gitHubProvider.Requests.All(r => r.Authorization == $"Bearer {FakeAccessToken}" && r.Accept.Contains("application/vnd.github+json")));
Check("the access token is never in a request URL", gitHubProvider.Requests.All(r => !r.Uri.Contains(FakeAccessToken)));
await GitHubCase("primary email not verified: email kept, not verified", GitHubUser, """[{"email":"octo@example.com","primary":true,"verified":false}]""", "GitHub|583231|octo@example.com|False|The Octocat");
await GitHubCase("only a non-primary verified email: no email", GitHubUser, """[{"email":"other@example.com","primary":false,"verified":true}]""", "GitHub|583231|-|False|The Octocat");
await GitHubCase("no email addresses: no email", GitHubUser, "[]", "GitHub|583231|-|False|The Octocat");
await GitHubCase("verified as the string \"true\": not verified", GitHubUser, """[{"email":"octo@example.com","primary":true,"verified":"true"}]""", "GitHub|583231|octo@example.com|False|The Octocat");
await GitHubCase("noreply primary address is reported as it is (the service refuses it)", GitHubUser, """[{"email":"583231+octocat@users.noreply.github.com","primary":true,"verified":true}]""", "GitHub|583231|583231+octocat@users.noreply.github.com|True|The Octocat");
await GitHubCase("/user/emails answers 403: identity without email", GitHubUser, HttpStatusCode.Forbidden, "GitHub|583231|-|False|The Octocat");
await GitHubCase("/user/emails answers 500: identity without email", GitHubUser, HttpStatusCode.InternalServerError, "GitHub|583231|-|False|The Octocat");
await GitHubCase("/user/emails is not JSON: identity without email", GitHubUser, "<html>oops</html>", "GitHub|583231|-|False|The Octocat");
await GitHubCase("/user/emails is an object, not a list: identity without email", GitHubUser, """{"email":"octo@example.com","primary":true,"verified":true}""", "GitHub|583231|-|False|The Octocat");
await GitHubCase("/user/emails network failure: identity without email", GitHubUser, new HttpRequestException("simulated"), "GitHub|583231|-|False|The Octocat");
await GitHubCase("no name: the login is used for display only", """{"id":7,"login":"octocat"}""", "[]", "GitHub|7|-|False|octocat");
await GitHubCase("/user answers 401: refused", HttpStatusCode.Unauthorized, GitHubEmails, "error");
await GitHubCase("/user answers 500: refused", HttpStatusCode.InternalServerError, GitHubEmails, "error");
await GitHubCase("/user is not JSON: refused", "not json", GitHubEmails, "error");
await GitHubCase("/user network failure: refused", new HttpRequestException("simulated"), GitHubEmails, "error");
await GitHubCase("id missing: refused", """{"login":"octocat"}""", GitHubEmails, "error");
await GitHubCase("id as a string: refused", """{"id":"583231","login":"octocat"}""", GitHubEmails, "error");
await GitHubCase("id 0: refused", """{"id":0}""", GitHubEmails, "error");
await GitHubCase("negative id: refused", """{"id":-5}""", GitHubEmails, "error");
await GitHubCase("fractional id: refused", """{"id":1.5}""", GitHubEmails, "error");
await GitHubCase("/user is a list: refused", """[{"id":1}]""", GitHubEmails, "error");
Check("adapter logs contain status codes only: no token, no email, no response body",
    gitHubLogs.Messages.Count > 0 && gitHubLogs.Messages.All(m => !m.Contains(FakeAccessToken) && !m.Contains("octo@example.com") && !m.Contains("oops") && !m.Contains("simulated")),
    string.Join(" | ", gitHubLogs.Messages));

Section("Adapter client: ExternalIdentityReader");
var reader = new ExternalIdentityReader([googleAdapter, gitHubAdapter]);
var readGoogle = await reader.ReadAsync(TicketContext("Google", """{"sub":"55","email":"g@gmail.com","email_verified":true}""", noNetwork));
Check("Google scheme uses the Google adapter", Show(readGoogle) == "Google|55|g@gmail.com|True|-", Show(readGoogle));
var readerGitHub = new FakeProvider();
readerGitHub.Answer(GitHubIdentityAdapter.UserEndpoint, GitHubUser);
readerGitHub.Answer(GitHubIdentityAdapter.EmailsEndpoint, GitHubEmails);
Check("GitHub scheme uses the GitHub adapter", (await reader.ReadAsync(TicketContext("GitHub", "{}", readerGitHub))).ProviderKey == "583231");
async Task<bool> ReaderRefuses(ExternalIdentityReader r, string scheme)
{
    try { await r.ReadAsync(TicketContext(scheme, """{"sub":"1"}""", noNetwork)); return false; } catch (ExternalIdentityException) { return true; }
}
Check("a provider without an adapter is refused", await ReaderRefuses(reader, "Microsoft"));
Check("an adapter that returns another provider's name is refused", await ReaderRefuses(new ExternalIdentityReader([new FixedAdapter("Google", new("GitHub", "1", null, false, null))]), "Google"));
Check("an adapter that returns an invalid key is refused", await ReaderRefuses(new ExternalIdentityReader([new FixedAdapter("Google", new("Google", "has space", null, false, null))]), "Google"));
var normalized = await new ExternalIdentityReader([new FixedAdapter("Google", new("Google", "1", null, true, null))]).ReadAsync(TicketContext("Google", "{}", noNetwork));
Check("an adapter claiming 'verified' without an email is corrected to not verified", !normalized.EmailVerified);

Section("External identity claims (no confusion with application claims)");
var stateStore = new ExternalAuthStateStore(TimeProvider.System);
var claimsIdentity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "provider-id"), new Claim(ClaimTypes.Role, "Admin"), new Claim(ClaimTypes.Email, "x@y.z"), new Claim(ClaimTypes.Name, "n")], "Google");
var issuedState = stateStore.Create();
ExternalIdentityClaims.Replace(claimsIdentity, new ExternalIdentity("Google", "109", "ana@gmail.com", true, "Ana"), issuedState);
Check("every provider claim is removed (no NameIdentifier, Role, Email or Name)",
    !claimsIdentity.Claims.Any(c => c.Type is ClaimTypes.NameIdentifier or ClaimTypes.Role or ClaimTypes.Email or ClaimTypes.Name));
Check("only photoapp:external:* claims are written", claimsIdentity.Claims.All(c => c.Type.StartsWith("photoapp:external:")), string.Join(",", claimsIdentity.Claims.Select(c => c.Type)));
Check("the identity has no role and no name for authorization", !new ClaimsPrincipal(claimsIdentity).IsInRole("Admin") && claimsIdentity.Name is null);
var roundTrip = ExternalIdentityClaims.Read(new ClaimsPrincipal(claimsIdentity));
Check("read back: same identity and state ID", roundTrip is not null && Show(roundTrip.Identity) == "Google|109|ana@gmail.com|True|Ana" && roundTrip.StateId == issuedState);
ClaimsPrincipal Tamper(Action<ClaimsIdentity> change)
{
    var copy = new ClaimsIdentity(claimsIdentity.Claims, "Google");
    change(copy);
    return new ClaimsPrincipal(copy);
}
void ReplaceClaim(ClaimsIdentity identity, string type, string value) { identity.RemoveClaim(identity.FindFirst(type)); identity.AddClaim(new Claim(type, value)); }
Check("read refuses an added Role claim", ExternalIdentityClaims.Read(Tamper(i => i.AddClaim(new Claim(ClaimTypes.Role, "Admin")))) is null);
Check("read refuses an added NameIdentifier claim", ExternalIdentityClaims.Read(Tamper(i => i.AddClaim(new Claim(ClaimTypes.NameIdentifier, "u")))) is null);
Check("read refuses a repeated claim", ExternalIdentityClaims.Read(Tamper(i => i.AddClaim(new Claim(ExternalIdentityClaims.KeyType, "2")))) is null);
Check("read refuses an unknown provider", ExternalIdentityClaims.Read(Tamper(i => ReplaceClaim(i, ExternalIdentityClaims.ProviderType, "Microsoft"))) is null);
Check("read refuses an invalid key", ExternalIdentityClaims.Read(Tamper(i => ReplaceClaim(i, ExternalIdentityClaims.KeyType, "a b"))) is null);
Check("read refuses an invalid verified flag", ExternalIdentityClaims.Read(Tamper(i => ReplaceClaim(i, ExternalIdentityClaims.EmailVerifiedType, "yes"))) is null);
Check("read refuses a malformed state ID", ExternalIdentityClaims.Read(Tamper(i => ReplaceClaim(i, ExternalIdentityClaims.StateType, "short"))) is null);
Check("read refuses a malformed email", ExternalIdentityClaims.Read(Tamper(i => ReplaceClaim(i, ExternalIdentityClaims.EmailType, "nope"))) is null);
Check("read refuses a missing key", ExternalIdentityClaims.Read(Tamper(i => i.RemoveClaim(i.FindFirst(ExternalIdentityClaims.KeyType)))) is null);
Check("read refuses two identities", ExternalIdentityClaims.Read(new ClaimsPrincipal([new ClaimsIdentity(claimsIdentity.Claims, "a"), new ClaimsIdentity("b")])) is null);
Check("read refuses no principal", ExternalIdentityClaims.Read(null) is null);
var withoutEmail = ExternalIdentityClaims.Read(Tamper(i => i.RemoveClaim(i.FindFirst(ExternalIdentityClaims.EmailType))));
Check("without an email claim the identity has no email and is not verified", withoutEmail is not null && withoutEmail.Identity.Email is null && !withoutEmail.Identity.EmailVerified);

Section("Single-use state: ExternalAuthStateStore (reservation contract)");
var clock = new ManualClock(DateTimeOffset.Parse("2026-12-03T12:00:00Z"));
var store = new ExternalAuthStateStore(clock);
var ids = Enumerable.Range(0, 200).Select(_ => store.Create()).ToList();
Check("state IDs are 43 base64url characters (256 bits) and unique", ids.All(ExternalAuthStateStore.IsWellFormed) && ids.Distinct().Count() == 200);

// Begin -> Complete -> replay
var one = ids[0];
Check("a new state is active", store.IsActive(one));
var r1 = store.TryBegin(one);
Check("the first TryBegin reserves the state with a reservation token", r1.Status == StateReservationStatus.Reserved && ExternalAuthStateStore.IsWellFormed(r1.Token));
Check("a second TryBegin while reserved gets InProgress (no token)", store.TryBegin(one) is { Status: StateReservationStatus.InProgress, Token: null });
Check("the reserved state is still active (it exists and has not expired)", store.IsActive(one));
Check("Complete with the reservation token succeeds", store.Complete(one, r1.Token!));
Check("completion followed by replay: TryBegin gets Unavailable", store.TryBegin(one).Status == StateReservationStatus.Unavailable);
Check("a second Complete with the same token fails (no second bearer token)", !store.Complete(one, r1.Token!));
Check("after completion the state is no longer active", !store.IsActive(one));

// Concurrent reservation attempts
var raced = ids[1];
var raceResults = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() => store.TryBegin(raced))));
Check("64 concurrent TryBegin: exactly one Reserved, 63 InProgress",
    raceResults.Count(r => r.Status == StateReservationStatus.Reserved) == 1 && raceResults.Count(r => r.Status == StateReservationStatus.InProgress) == 63,
    string.Join(",", raceResults.GroupBy(r => r.Status).Select(g => $"{g.Key}={g.Count()}")));
var winnerToken = raceResults.Single(r => r.Status == StateReservationStatus.Reserved).Token!;
var completes = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => store.Complete(raced, winnerToken))));
Check("32 concurrent Complete with the winning token: exactly one succeeds", completes.Count(c => c) == 1, completes.Count(c => c).ToString());

// Ownership: only the current holder can complete, release or revoke
var owned = ids[2];
var holder = store.TryBegin(owned).Token!;
Check("Complete with a wrong token fails and leaves the reservation", !store.Complete(owned, "x".PadRight(43, 'x')) && store.TryBegin(owned).Status == StateReservationStatus.InProgress);
Check("Release with a wrong token fails", !store.Release(owned, "y".PadRight(43, 'y')));
Check("Revoke with a wrong token fails: a concurrent request cannot revoke someone else's reservation", !store.Revoke(owned, "z".PadRight(43, 'z')) && store.IsActive(owned));
Check("Release by the holder makes the state active again", store.Release(owned, holder) && store.IsActive(owned));
var second = store.TryBegin(owned);
Check("release followed by a new reservation: a new, different token", second.Status == StateReservationStatus.Reserved && second.Token != holder);
Check("the stale (released) token cannot complete the newer reservation", !store.Complete(owned, holder));
Check("the stale token cannot release the newer reservation", !store.Release(owned, holder));
Check("the stale token cannot revoke the newer reservation", !store.Revoke(owned, holder));
Check("the current holder can still complete it", store.Complete(owned, second.Token!));
var unreserved = ids[3];
Check("Revoke without a reservation fails (only a holder revokes)", !store.Revoke(unreserved, "q".PadRight(43, 'q')) && store.IsActive(unreserved));

// Revocation during a reservation
var revoked = ids[4];
var revokeHolder = store.TryBegin(revoked).Token!;
Check("revocation by the holder during the reservation removes the state", store.Revoke(revoked, revokeHolder));
Check("a revoked state can never be reserved, completed or released again",
    store.TryBegin(revoked).Status == StateReservationStatus.Unavailable && !store.Complete(revoked, revokeHolder) && !store.Release(revoked, revokeHolder) && !store.IsActive(revoked));

// Invalidation (Step 9A.4 safeguard A), on a separate store and clock so the expiry checks below are unaffected
var invalidationClock = new ManualClock(DateTimeOffset.Parse("2026-12-03T12:00:00Z"));
var invalidation = new ExternalAuthStateStore(invalidationClock);
var idle = invalidation.Create();
var bystander = invalidation.Create();
Check("Invalidate of an active, unreserved state succeeds", invalidation.Invalidate(idle));
Check("an invalidated state can never be reserved again (a copied cookie cannot start another operation)",
    invalidation.TryBegin(idle).Status == StateReservationStatus.Unavailable && !invalidation.IsActive(idle));
Check("WasInvalidated tells an invalidated state apart from a used or unknown one",
    invalidation.WasInvalidated(idle) && !invalidation.WasInvalidated(bystander) && !invalidation.WasInvalidated("u".PadRight(43, 'u')));
Check("invalidating one state leaves every other state untouched", invalidation.IsActive(bystander) && invalidation.TryBegin(bystander).Status == StateReservationStatus.Reserved);
Check("Invalidate of an unknown state does nothing", !invalidation.Invalidate("v".PadRight(43, 'v')));
var held = invalidation.Create();
var heldToken = invalidation.TryBegin(held).Token!;
Check("Invalidate of a reserved (InProgress) state succeeds without handing out its reservation", invalidation.Invalidate(held));
Check("the holder's Complete then fails: no bearer token", !invalidation.Complete(held, heldToken));
Check("the holder's Release then fails, and the state stays unusable", !invalidation.Release(held, heldToken) && invalidation.TryBegin(held).Status == StateReservationStatus.Unavailable);
Check("the holder's Revoke does not remove the invalidation marker", !invalidation.Revoke(held, heldToken) && invalidation.WasInvalidated(held));
var completedFirst = invalidation.Create();
var completedToken = invalidation.TryBegin(completedFirst).Token!;
Check("Complete before Invalidate: the completion stands and Invalidate finds nothing", invalidation.Complete(completedFirst, completedToken) && !invalidation.Invalidate(completedFirst) && !invalidation.WasInvalidated(completedFirst));
var releasedFirst = invalidation.Create();
var releasedToken = invalidation.TryBegin(releasedFirst).Token!;
Check("Release before Invalidate: the released state is invalidated", invalidation.Release(releasedFirst, releasedToken) && invalidation.Invalidate(releasedFirst) && invalidation.TryBegin(releasedFirst).Status == StateReservationStatus.Unavailable);
var completeRace = new Dictionary<string, int> { ["completed"] = 0, ["invalidated"] = 0, ["violations"] = 0 };
var releaseRace = new Dictionary<string, int> { ["released first"] = 0, ["invalidated first"] = 0, ["violations"] = 0 };
for (var round = 0; round < 200; round++)
{
    var id = invalidation.Create();
    var token = invalidation.TryBegin(id).Token!;
    var complete = Task.Run(() => invalidation.Complete(id, token));
    var invalidate = Task.Run(() => invalidation.Invalidate(id));
    var (c, i) = (await complete, await invalidate);
    if (c && !i) completeRace["completed"]++;
    else if (i && !c) completeRace["invalidated"]++;
    else completeRace["violations"]++;
    if (invalidation.TryBegin(id).Status != StateReservationStatus.Unavailable) completeRace["violations"]++;

    var id2 = invalidation.Create();
    var token2 = invalidation.TryBegin(id2).Token!;
    var release = Task.Run(() => invalidation.Release(id2, token2));
    var invalidate2 = Task.Run(() => invalidation.Invalidate(id2));
    var (r, i2) = (await release, await invalidate2);
    if (!i2) releaseRace["violations"]++;
    else if (r) releaseRace["released first"]++;
    else releaseRace["invalidated first"]++;
    if (invalidation.TryBegin(id2).Status != StateReservationStatus.Unavailable) releaseRace["violations"]++;
}
Check("200 rounds of concurrent Complete and Invalidate: exactly one wins each time; an invalidated state never completes",
    completeRace["violations"] == 0 && completeRace["completed"] + completeRace["invalidated"] == 200, string.Join(" ", completeRace.Select(p => $"{p.Key}={p.Value}")));
Check("200 rounds of concurrent Release and Invalidate: the state always ends invalidated and unusable",
    releaseRace["violations"] == 0, string.Join(" ", releaseRace.Select(p => $"{p.Key}={p.Value}")));
var expiring = invalidation.Create();
invalidationClock.Advance(TimeSpan.FromMinutes(5));
invalidation.Invalidate(expiring);
invalidationClock.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
Check("an invalidation marker lasts until the state's original expiry, not longer", invalidation.WasInvalidated(expiring));
invalidationClock.Advance(TimeSpan.FromSeconds(2));
Check("after the original expiry the marker is gone, and Create removes it from memory",
    !invalidation.WasInvalidated(expiring) && invalidation.Create() is { } afterExpiry && invalidation.Count == 1 && invalidation.IsActive(afterExpiry), invalidation.Count.ToString());
Check("Invalidate of an expired state does nothing", !invalidation.Invalidate(expiring));

// Concurrent completion and release by the holder: exactly one of them takes effect
var mixed = 0; var bothFailed = 0; var completedOnly = 0; var releasedOnly = 0;
for (var round = 0; round < 50; round++)
{
    var id = store.Create();
    var token = store.TryBegin(id).Token!;
    var complete = Task.Run(() => store.Complete(id, token));
    var release = Task.Run(() => store.Release(id, token));
    var (c, r) = (await complete, await release);
    if (c && r)
    {
        // Whichever runs first ends the reservation, so the other must fail. Both succeeding breaks the contract.
        mixed++;
    }
    else if (!c && !r) bothFailed++;
    else if (c) completedOnly++;
    else releasedOnly++;
    // Whatever happened, the state is either gone (completed) or active and reservable again (released).
    var after = store.TryBegin(id);
    if (c && after.Status != StateReservationStatus.Unavailable) mixed++;
    if (!c && after.Status != StateReservationStatus.Reserved) mixed++;
}
Check("50 rounds of concurrent Complete and Release by the holder: exactly one takes effect each time, never both",
    mixed == 0 && bothFailed == 0 && completedOnly + releasedOnly == 50, $"violations={mixed} bothFailed={bothFailed} completed={completedOnly} released={releasedOnly}");

// Expiry: before, during and after a reservation; release never extends it
var expiresBefore = store.Create();
var expiresDuring = store.Create();
var duringToken = store.TryBegin(expiresDuring).Token!;
var releaseLate = store.Create();
var releaseLateToken = store.TryBegin(releaseLate).Token!;
var extend = store.Create();
clock.Advance(TimeSpan.FromMinutes(9));
var extendToken = store.TryBegin(extend).Token!;
Check("release one minute before expiry succeeds", store.Release(extend, extendToken));
clock.Advance(TimeSpan.FromMinutes(1) - TimeSpan.FromSeconds(1));
Check("still active one second before 10 minutes", store.IsActive(expiresBefore));
clock.Advance(TimeSpan.FromSeconds(2));
Check("release did not extend the expiry: the released state expired at the original time", !store.IsActive(extend) && store.TryBegin(extend).Status == StateReservationStatus.Unavailable);
Check("expiration before reservation: TryBegin gets Unavailable", store.TryBegin(expiresBefore).Status == StateReservationStatus.Unavailable);
Check("expiration during the reservation: Complete fails, so no bearer token may be issued", !store.Complete(expiresDuring, duringToken));
Check("release after expiration fails, and the state never becomes active again", !store.Release(releaseLate, releaseLateToken) && !store.IsActive(releaseLate) && store.TryBegin(releaseLate).Status == StateReservationStatus.Unavailable);

// Cleanup, capacity and restart
var fresh = store.Create();
Check("creating a new state removes every expired one (reserved or not)", store.Count == 1 && store.IsActive(fresh), store.Count.ToString());
Check("a new store (an application restart) knows no unfinished state", new ExternalAuthStateStore(clock).TryBegin(fresh).Status == StateReservationStatus.Unavailable);

var full = new ExternalAuthStateStore(clock);
var created = 0; var refused = 0;
await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
{
    for (var i = 0; i < 700; i++)   // 16 x 700 = 11,200 attempts at the same time
    {
        try { full.Create(); Interlocked.Increment(ref created); }
        catch (InvalidOperationException) { Interlocked.Increment(ref refused); }
    }
})));
Check($"concurrent creation: exactly {ExternalAuthStateStore.MaxActiveStates} states, the other 1,200 refused",
    created == ExternalAuthStateStore.MaxActiveStates && refused == 1_200 && full.Count == ExternalAuthStateStore.MaxActiveStates, $"created={created} refused={refused} count={full.Count}");
var refusedWhenFull = false;
try { full.Create(); } catch (InvalidOperationException) { refusedWhenFull = true; }
Check("a full store refuses new states", refusedWhenFull);
clock.Advance(TimeSpan.FromMinutes(11));
var recovered = full.Create();
Check("after the states expire, capacity recovers: a new state is created and the expired ones are gone", full.IsActive(recovered) && full.Count == 1, full.Count.ToString());

Section("Sign-in secrets never reach a log sink (SensitiveAuthLogging, every level enabled)");
{
    var capture = new FullLogCapture();
    var logServices = new ServiceCollection();
    logServices.AddLogging(logging => { logging.ClearProviders(); logging.AddProvider(capture); logging.SetMinimumLevel(LogLevel.Trace); });
    logServices.AddSensitiveAuthLogProtection();
    // A configuration override that tries to switch everything on is applied too; the protection must hold anyway.
    logServices.Configure<LoggerFilterOptions>(options => options.Rules.Add(new LoggerFilterRule(null, "Microsoft.AspNetCore.Authentication", LogLevel.Trace, null)));
    // A plain service provider for this check only (the same container the host builds).
    var logProvider = new DefaultServiceProviderFactory().CreateServiceProvider(logServices);
    var factory = logProvider.GetRequiredService<ILoggerFactory>();
    var logAccessor = logProvider.GetRequiredService<IHttpContextAccessor>();
    var secret = new Dictionary<string, string>
    {
        ["authorization code"] = "syn-code-" + Guid.NewGuid().ToString("N"),
        ["OAuth state"] = "syn state with spaces & symbols %%",
        ["reservation token"] = "syn-reservation-" + Guid.NewGuid().ToString("N"),
        ["provider access token"] = "gho_" + Guid.NewGuid().ToString("N"),
        ["application bearer token"] = "CfDJ8syn" + Guid.NewGuid().ToString("N"),
        ["client secret"] = "syn-client-secret-" + Guid.NewGuid().ToString("N"),
        ["password"] = "Syn!Pass " + Guid.NewGuid().ToString("N")[..8],
        ["external cookie"] = "PhotoApp.External=CfDJ8" + Guid.NewGuid().ToString("N"),
        ["provider error body"] = "{\"error_description\":\"syn-provider-error-" + Guid.NewGuid().ToString("N") + "\"}",
        ["raw provider answer"] = "{\"sub\":\"syn-raw-" + Guid.NewGuid().ToString("N") + "\"}",
    };
    var all = string.Join(" ", secret.Values);

    // 1. Authentication handler categories: message, structured values, exception (with inner) and scope.
    foreach (var category in new[] { "Microsoft.AspNetCore.Authentication.Google.GoogleHandler", "Microsoft.AspNetCore.Authentication.OAuth.OAuthHandler`1[[x]]", "Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationHandler", "Microsoft.AspNetCore.Authentication.BearerToken.BearerTokenHandler" })
    {
        var logger = factory.CreateLogger(category);
        using (logger.BeginScope(new Dictionary<string, object> { ["scope"] = all }))
        {
            logger.Log(LogLevel.Trace, new EventId(4, "HandleChallenge"), "HandleChallenge with Location: {Location}; and Set-Cookie: {Cookie}. AuthenticationScheme: {AuthenticationScheme}", all, all, "Google");
            logger.LogInformation(new EventId(17, "RemoteAuthenticationFailed"), new InvalidOperationException(all, new HttpRequestException(all)), "Error from RemoteAuthentication: {ErrorMessage}.", all);
        }
    }
    var authEntries = capture.Entries.ToList();
    Check("authentication handler entries are still written (sanitised diagnostics remain)", authEntries.Count == 8 && authEntries.All(e => e.Contains("Authentication event")), authEntries.Count.ToString());
    Check("they keep the event name and scheme", authEntries.Any(e => e.Contains("HandleChallenge (4)") && e.Contains("scheme Google")) && authEntries.Any(e => e.Contains("RemoteAuthenticationFailed (17)") && e.Contains("System.InvalidOperationException <- System.Net.Http.HttpRequestException")));
    var authLeaks = secret.Where(p => authEntries.Any(e => e.Contains(p.Value))).Select(p => p.Key).ToList();
    Check("no synthetic secret in their message, structured values, exception output or scopes", authLeaks.Count == 0, string.Join(", ", authLeaks));
    Check("their exception objects and scopes are not passed on", authEntries.All(e => !e.Contains("| exception:") && !e.Contains("| scope:")));

    // 2. Request logs: the query string is removed from message and structured values, the rest stays.
    capture.Entries.Clear();
    var hosting = factory.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics");
    hosting.Log(LogLevel.Information, new EventId(1, "RequestStarting"), new HostingLikeEntry("?code=" + Uri.EscapeDataString(secret["authorization code"]) + "&state=" + Uri.EscapeDataString(secret["OAuth state"])), null, (entry, _) => entry.ToString());
    var request = capture.Entries.Single();
    Check("the request log keeps method and path", request.Contains("Request starting HTTP/1.1 GET http://127.0.0.1/api/auth/external/signin-google") && request.Contains("query string removed"), request);
    Check("the request log has no query string: no code, no state (message and structured values)",
        !request.Contains("code=") && !request.Contains(Uri.EscapeDataString(secret["authorization code"])) && !request.Contains("QueryString="), request);

    // 3. During an external sign-in request, no exception message of any category is written.
    capture.Entries.Clear();
    var efLogger = factory.CreateLogger("Microsoft.EntityFrameworkCore.Database.Command");
    var syntheticDb = new SyntheticDbException(all, "23502", new InvalidOperationException(all));
    logAccessor.HttpContext = new DefaultHttpContext { Request = { Path = "/api/auth/external/register" } };
    efLogger.LogError(new EventId(20102, "CommandError"), syntheticDb, "Failed executing DbCommand ({elapsed}ms)", 3);
    // Like EF Core's SaveChangesFailed: the exception text is ALSO a value of the message itself.
    var updateLogger = factory.CreateLogger("Microsoft.EntityFrameworkCore.Update");
    updateLogger.LogError(new EventId(10000, "SaveChangesFailed"), syntheticDb, "An exception occurred in the database while saving changes for context type '{contextType}'.{newline}{error}", "AppDbContext", Environment.NewLine, syntheticDb.ToString());
    logAccessor.HttpContext = new DefaultHttpContext { Request = { Path = "/api/photos" } };
    efLogger.LogError(new EventId(20102, "CommandError"), new InvalidOperationException("ordinary-error-text"), "Failed executing DbCommand ({elapsed}ms)", 4);
    logAccessor.HttpContext = null;
    var entries = capture.Entries.ToList();
    var duringSignIn = entries[0];
    var updateEntry = entries[1];
    var elsewhere = entries[2];
    Check("during an external sign-in: the entry keeps category, event id and name, level, exception types and the database error code",
        duringSignIn.Contains("Microsoft.EntityFrameworkCore.Database.Command: event CommandError (20102) at level Error")
        && duringSignIn.Contains("SyntheticDbException (SqlState 23502) <- System.InvalidOperationException") && duringSignIn.Contains(" at "), duringSignIn);
    Check("during an external sign-in: the original message, its structured values and the exception object are not passed on",
        !duringSignIn.Contains("Failed executing DbCommand") && !duringSignIn.Contains("| elapsed=") && !duringSignIn.Contains("{OriginalFormat}") && !duringSignIn.Contains("| exception:"), duringSignIn);
    Check("during an external sign-in: no exception message or inner exception message, also when the provider calls the formatter",
        !secret.Values.Any(duringSignIn.Contains), duringSignIn);
    Check("an EF Core Update error whose message embeds the exception text: sanitised event information only",
        updateEntry.Contains("Microsoft.EntityFrameworkCore.Update: event SaveChangesFailed (10000) at level Error") && updateEntry.Contains("SqlState 23502")
        && !updateEntry.Contains("An exception occurred in the database") && !updateEntry.Contains("contextType=") && !secret.Values.Any(updateEntry.Contains), updateEntry);
    Check("other requests keep their full exception (outside the sign-in endpoints nothing changes)", elsewhere.Contains("| exception:") && elsewhere.Contains("ordinary-error-text"), elsewhere);
    var described = SensitiveAuthLogging.DescribeException(syntheticDb);
    Check("DescribeException gives types, SqlState and a stack trace, never a message", described.Contains("SqlState 23502") && !secret.Values.Any(described.Contains));
}

Section("Request guard for the external POST endpoints (used from Step 9A.4)");
ExternalRequestProblem Guard(string method, string? origin, string? contentType, string? secondOrigin = null)
{
    var context = new DefaultHttpContext();
    context.Request.Method = method;
    if (origin is not null) context.Request.Headers.Origin = secondOrigin is null ? origin : new Microsoft.Extensions.Primitives.StringValues([origin, secondOrigin]);
    if (contentType is not null) context.Request.ContentType = contentType;
    return ExternalAuthRequestGuard.Check(context.Request, Frontend);
}
Check("POST, frontend origin, application/json: accepted", Guard("POST", Frontend, "application/json") == ExternalRequestProblem.None);
Check("application/json; charset=utf-8: accepted", Guard("POST", Frontend, "application/json; charset=utf-8") == ExternalRequestProblem.None);
Check("GET: refused", Guard("GET", Frontend, "application/json") == ExternalRequestProblem.WrongMethod);
Check("no Origin header: refused", Guard("POST", null, "application/json") == ExternalRequestProblem.WrongOrigin);
foreach (var origin in new[] { "http://evil.example", "http://localhost:5173/", "https://localhost:5173", "HTTP://LOCALHOST:5173", "null", "" })
{
    Check($"Origin \"{origin}\": refused", Guard("POST", origin, "application/json") == ExternalRequestProblem.WrongOrigin);
}
Check("two Origin values: refused", Guard("POST", Frontend, "application/json", "http://evil.example") == ExternalRequestProblem.WrongOrigin);
foreach (var type in new[] { "text/plain", "application/x-www-form-urlencoded", "multipart/form-data; boundary=x", "application/jsonx", "application/json; charset=latin1", "" })
{
    Check($"Content-Type \"{type}\": refused", Guard("POST", Frontend, type) == ExternalRequestProblem.WrongContentType);
}
Check("no Content-Type: refused", Guard("POST", Frontend, null) == ExternalRequestProblem.WrongContentType);

// =====================================================================================
// A real HTTP server on a free local port, with the real authentication setup and the real controllers.
var blocked = new FakeProvider();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production", ContentRootPath = AppContext.BaseDirectory });
builder.Configuration.Sources.Clear();
builder.Configuration.AddInMemoryCollection(allValid);
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
builder.Services.AddPhotoAppAuthentication(builder.Configuration, Frontend);
builder.Services.AddPhotoAppCors(Frontend);
// What ExternalAuthController needs to be created (Step 9A.4). There is NO database: the DbContext points to a host
// under .invalid, which never resolves, so any accidental database use fails instead of reaching a real server.
builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql("Host=no-database.harness.invalid;Database=none;Username=none;Password=none"));
builder.Services.AddIdentityCore<ApplicationUser>().AddRoles<IdentityRole>().AddEntityFrameworkStores<AppDbContext>().AddSignInManager();
builder.Services.AddSingleton<ISubscriptionStrategy, FreeStrategy>();
builder.Services.AddSingleton<ISubscriptionStrategy, ProStrategy>();
builder.Services.AddSingleton<ISubscriptionStrategy, GoldStrategy>();
builder.Services.AddScoped<SubscriptionService>();
builder.Services.AddScoped<ExternalLoginService>();
// Activities are only recorded in memory here.
var recorder = new RecordingObserver();
builder.Services.AddSingleton<IActivityObserver>(recorder);
builder.Services.AddScoped<ActivityPublisher>();
// Every request a provider handler sends to Google or GitHub (token exchange, user information) stays in this process.
builder.Services.PostConfigure<GoogleOptions>("Google", o => o.Backchannel = new HttpClient(blocked));
builder.Services.PostConfigure<OAuthOptions>("GitHub", o => o.Backchannel = new HttpClient(blocked));
builder.Services.AddAuthorization();
// The session cookie's own clock, for the expiry tests. It starts one day ahead of the real time, so Identity's
// security stamp check (every 5 minutes, measured with the real clock) never runs here: this harness has no database.
var sessionClock = new ManualClock(DateTimeOffset.UtcNow.AddDays(1));
builder.Services.PostConfigure<CookieAuthenticationOptions>(Session, o => o.TimeProvider = sessionClock);
// Everything any log provider would receive, at every level, to prove that no cookie or token is ever logged.
var hostLogs = new FullLogCapture();
builder.Logging.AddProvider(hostLogs);
builder.Logging.SetMinimumLevel(LogLevel.Trace);
builder.Services.AddControllers().ConfigureApplicationPartManager(manager =>
{
    if (!manager.ApplicationParts.Any(part => part.Name == typeof(ExternalAuthController).Assembly.GetName().Name))
    {
        manager.ApplicationParts.Add(new AssemblyPart(typeof(ExternalAuthController).Assembly));
    }
});

var app = builder.Build();
// The same order as Program.cs: activity logging, the exception handler, CORS (default policy Frontend),
// then authentication and authorization.
app.UseMiddleware<ActivityMiddleware>();
app.UseExceptionHandler(new ExceptionHandlerOptions
{
    ExceptionHandler = async context =>
    {
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync("An unexpected error occurred. Please try again.");
    }
});
app.UseCors(CorsPolicies.Frontend);
app.UseAuthentication();
app.UseSessionOriginGuard();
app.UseAuthorization();

ClaimsPrincipal Principal(string role) => new(new ClaimsIdentity(
    [new Claim(ClaimTypes.NameIdentifier, "harness-user"), new Claim(ClaimTypes.Role, role)], "harness", ClaimTypes.Name, ClaimTypes.Role));

// Test-only endpoints. They exist only in this harness, never in the API.
app.MapGet("/harness/protected", () => "ok").RequireAuthorization();
app.MapGet("/harness/admin", () => "ok").RequireAuthorization(policy => policy.RequireRole("Admin"));
app.MapGet("/harness/bearer/{role}", async (HttpContext context, string role) =>
{
    await context.SignInAsync(Bearer, Principal(role));
    return Results.Empty;
});
// Test-only: a browser session cookie for a harness principal (no database). expired: a ticket that already ended.
app.MapGet("/harness/session/{role}", async (HttpContext context, string role, bool expired = false) =>
{
    var properties = new AuthenticationProperties();
    if (expired) { properties.IssuedUtc = sessionClock.GetUtcNow().AddHours(-9); properties.ExpiresUtc = sessionClock.GetUtcNow().AddHours(-1); }
    await context.SignInAsync(Session, Principal(role), properties);
    return Results.Ok();
});
// Test-only change endpoints WITHOUT any authorization, so only SessionOriginGuard decides. Each counts its calls,
// to prove that a refused request never runs the endpoint.
var changes = 0;
app.MapMethods("/harness/change", ["POST", "PUT", "PATCH", "DELETE"], () => { Interlocked.Increment(ref changes); return "changed"; });
app.MapPost("/harness/upload", async (HttpContext context) =>
{
    var form = await context.Request.ReadFormAsync();
    Interlocked.Increment(ref changes);
    return form.Files.Count.ToString();
});
app.MapGet("/api/auth/external/harness-issue/{role}", async (HttpContext context, string role, bool expired = false) =>
{
    var properties = new AuthenticationProperties();
    if (expired) { properties.IssuedUtc = DateTimeOffset.UtcNow.AddMinutes(-20); properties.ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(-10); }
    await context.SignInAsync(External, Principal(role), properties);
    return Results.Ok();
});
app.MapGet("/api/auth/external/harness-read", async (HttpContext context) =>
{
    var result = await context.AuthenticateAsync(External);
    return result.Succeeded
        ? Results.Ok(new { minutes = (result.Properties!.ExpiresUtc!.Value - result.Properties.IssuedUtc!.Value).TotalMinutes })
        : Results.Unauthorized();
});
app.MapGet("/api/auth/external/harness-requires-cookie", () => "ok")
    .RequireAuthorization(policy => policy.AddAuthenticationSchemes(External).RequireAuthenticatedUser());
// The same attempt binding as the real start endpoint (ExternalSignInAttempts.BeginAsync), without its fixed redirect.
app.MapGet("/harness/challenge/{provider}", async (HttpContext context, string provider) =>
{
    var properties = new AuthenticationProperties { RedirectUri = "/harness/after" };
    await ExternalSignInAttempts.BeginAsync(context, properties);
    return Results.Challenge(properties, [provider]);
});
app.MapMethods("/api/auth/external/harness-any", ["GET", "POST", "PUT", "DELETE", "PATCH"], () => "ok").RequireCors(CorsPolicies.ExternalAuth);
app.MapGet("/api/auth/external/harness-claims", async (HttpContext context, ExternalAuthStateStore states) =>
{
    var result = await context.AuthenticateAsync(External);
    if (!result.Succeeded) return Results.Unauthorized();
    var state = ExternalIdentityClaims.Read(result.Principal);
    var i = state?.Identity;
    return Results.Ok(new
    {
        types = result.Principal!.Claims.Select(c => c.Type).Order().ToArray(),
        identity = i is null ? null : $"{i.Provider}|{i.ProviderKey}|{i.Email ?? "-"}|{i.EmailVerified}|{i.DisplayName ?? "-"}",
        stateActive = state is not null && states.IsActive(state.StateId),
        stateId = state?.StateId,
        tokens = result.Properties!.GetTokens().Count(),
    });
});
app.MapControllers();

await app.StartAsync();
var baseUrl = app.Urls.Single();
using var http = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = new Uri(baseUrl) };

async Task<HttpResponseMessage> Send(HttpMethod method, string url, string? bearer = null, string? cookieHeader = null, Dictionary<string, string>? headers = null)
{
    var request = new HttpRequestMessage(method, url);
    if (bearer is not null) request.Headers.Authorization = new("Bearer", bearer);
    // An empty cookie (for example when issuing one failed) is simply not sent.
    if (!string.IsNullOrEmpty(cookieHeader)) request.Headers.Add("Cookie", cookieHeader);
    foreach (var (name, value) in headers ?? []) request.Headers.TryAddWithoutValidation(name, value);
    return await http.SendAsync(request);
}
Task<HttpResponseMessage> Get(string url, string? bearer = null, string? cookieHeader = null) => Send(HttpMethod.Get, url, bearer, cookieHeader);
string CookiePair(HttpResponseMessage response, string name) =>
    response.Headers.TryGetValues("Set-Cookie", out var values) ? values.Where(v => v.StartsWith(name + "=")).Select(v => v.Split(';')[0]).FirstOrDefault() ?? "" : "";
string SetCookie(HttpResponseMessage response, string name) =>
    response.Headers.TryGetValues("Set-Cookie", out var values) ? values.FirstOrDefault(v => v.StartsWith(name + "=")) ?? "" : "";
string Header(HttpResponseMessage response, string name) =>
    response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : "(none)";
string Cors(HttpResponseMessage response) =>
    $"status {(int)response.StatusCode}; allow-origin {Header(response, "Access-Control-Allow-Origin")}; allow-credentials {Header(response, "Access-Control-Allow-Credentials")}; " +
    $"allow-methods {Header(response, "Access-Control-Allow-Methods")}; allow-headers {Header(response, "Access-Control-Allow-Headers")}";
async Task<string> BearerToken(string role)
{
    var response = await Get($"/harness/bearer/{role}");
    return response.IsSuccessStatusCode
        ? JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("accessToken").GetString() ?? ""
        : "";
}

// One failing step must not hide the others: an exception ends only its own section, as a failed check.
async Task Run(string name, Func<Task> body)
{
    Section(name);
    try { await body(); }
    catch (Exception error) { Check($"{name}: section completed without an exception", false, $"{error.GetType().Name}: {error.Message}"); }
}

var userToken = "";
var adminToken = "";
var userSession = "";
var adminSession = "";
var adminCookie = "";
var haveCookie = false;
const string NoCookie = "skipped: no external cookie was issued";

try
{
    // =====================================================================================
    await Run("Providers endpoint (real ExternalAuthController)", async () =>
    {
        var response = await Get("/api/auth/external/providers");
        var body = await response.Content.ReadAsStringAsync();
        Check("lists the configured providers", response.StatusCode == HttpStatusCode.OK && body == "[\"Google\",\"GitHub\"]", $"{(int)response.StatusCode} {body}");
    });

    // =====================================================================================
    await Run("Bearer authentication is unchanged", async () =>
    {
        userToken = await BearerToken("User");
        adminToken = await BearerToken("Admin");
        Check("bearer tokens were issued", userToken.Length > 20 && adminToken.Length > 20);
        Check("no token: 401", (await Get("/harness/protected")).StatusCode == HttpStatusCode.Unauthorized);
        Check("user token: 200", (await Get("/harness/protected", userToken)).StatusCode == HttpStatusCode.OK);
        Check("user token on an admin endpoint: 403", (await Get("/harness/admin", userToken)).StatusCode == HttpStatusCode.Forbidden);
        Check("admin token on an admin endpoint: 200", (await Get("/harness/admin", adminToken)).StatusCode == HttpStatusCode.OK);
        Check("invalid token: 401", (await Get("/harness/protected", "not-a-real-token")).StatusCode == HttpStatusCode.Unauthorized);
        var unauthorized = await Get("/harness/protected");
        var forbidden = await Get("/harness/admin", userToken);
        Check("401 and 403 have no Location header (no redirect to Google, GitHub or a login page)",
            unauthorized.Headers.Location is null && forbidden.Headers.Location is null);
        Check("401 has the bearer challenge header", unauthorized.Headers.WwwAuthenticate.ToString() == "Bearer", unauthorized.Headers.WwwAuthenticate.ToString());
    });

    // =====================================================================================
    await Run("External cookie: issuing, path, expiry", async () =>
    {
        var issued = await Get("/api/auth/external/harness-issue/Admin");
        adminCookie = CookiePair(issued, "PhotoApp.External");
        var setCookie = SetCookie(issued, "PhotoApp.External");
        haveCookie = issued.StatusCode == HttpStatusCode.OK && adminCookie.Length > 20;
        Check("a valid external cookie was issued", haveCookie, $"{(int)issued.StatusCode} {setCookie}");
        Check("Set-Cookie has path=/api/auth/external, httponly and samesite=lax",
            setCookie.Contains("path=/api/auth/external", StringComparison.OrdinalIgnoreCase)
            && setCookie.Contains("httponly", StringComparison.OrdinalIgnoreCase)
            && setCookie.Contains("samesite=lax", StringComparison.OrdinalIgnoreCase), setCookie);
        Check("Set-Cookie is a session cookie, not Secure on plain HTTP (SameAsRequest)",
            haveCookie && !setCookie.Split(';').Any(part => part.Trim().Equals("secure", StringComparison.OrdinalIgnoreCase))
            && !setCookie.Contains("expires=", StringComparison.OrdinalIgnoreCase), haveCookie ? setCookie : NoCookie);
        var read = await Get("/api/auth/external/harness-read", cookieHeader: adminCookie);
        var readBody = await read.Content.ReadAsStringAsync();
        Check("positive control: the external scheme accepts the cookie", haveCookie && read.StatusCode == HttpStatusCode.OK, haveCookie ? $"{(int)read.StatusCode} {readBody}" : NoCookie);
        Check("its ticket expires 10 minutes after it was issued",
            read.StatusCode == HttpStatusCode.OK && JsonDocument.Parse(readBody).RootElement.GetProperty("minutes").GetDouble() == 10, readBody);

        var expiredResponse = await Get("/api/auth/external/harness-issue/User?expired=true");
        var expiredCookie = CookiePair(expiredResponse, "PhotoApp.External");
        Check("an expired cookie was issued for the next check", expiredCookie.Length > 20, $"{(int)expiredResponse.StatusCode}");
        Check("an expired external cookie is rejected by the server",
            expiredCookie.Length > 20 && (await Get("/api/auth/external/harness-read", cookieHeader: expiredCookie)).StatusCode == HttpStatusCode.Unauthorized);
        if (haveCookie)
        {
            var value = adminCookie.Split('=', 2)[1];
            var tampered = "PhotoApp.External=" + value[..^4] + (value.EndsWith("AAAA") ? "BBBB" : "AAAA");
            Check("a changed external cookie is rejected", (await Get("/api/auth/external/harness-read", cookieHeader: tampered)).StatusCode == HttpStatusCode.Unauthorized);
        }
        else
        {
            Check("a changed external cookie is rejected", false, NoCookie);
        }
        var cookieOnly = await Get("/api/auth/external/harness-requires-cookie");
        Check("the cookie scheme answers 401 instead of redirecting to a login page", cookieOnly.StatusCode == HttpStatusCode.Unauthorized && cookieOnly.Headers.Location is null, $"{(int)cookieOnly.StatusCode} {cookieOnly.Headers.Location}");
    });

    // =====================================================================================
    await Run("The external cookie never authorizes the API", async () =>
    {
        // Even if a browser sent the cookie outside its path, the API ignores it. Every check needs a real cookie.
        async Task CookieCheck(string name, string url, string? bearer, HttpStatusCode expected)
        {
            if (!haveCookie) { Check(name, false, NoCookie); return; }
            var response = await Get(url, bearer, adminCookie);
            Check(name, response.StatusCode == expected && response.Headers.Location is null, $"{(int)response.StatusCode} {response.Headers.Location}");
        }
        await CookieCheck("cookie (with Admin role) and no token on a protected endpoint: 401", "/harness/protected", null, HttpStatusCode.Unauthorized);
        await CookieCheck("cookie (with Admin role) and no token on an admin endpoint: 401", "/harness/admin", null, HttpStatusCode.Unauthorized);
        await CookieCheck("cookie (with Admin role) plus a user token on an admin endpoint: still 403", "/harness/admin", userToken, HttpStatusCode.Forbidden);
        foreach (var url in new[] { "/api/auth/me", "/api/subscription", "/api/admin/users", "/api/admin/activities" })
        {
            await CookieCheck($"real endpoint {url} with the cookie and no token: 401 without redirect", url, null, HttpStatusCode.Unauthorized);
        }
        await CookieCheck("real endpoint /api/admin/users with a user token and an Admin cookie: 403", "/api/admin/users", userToken, HttpStatusCode.Forbidden);
    });

    // =====================================================================================
    await Run("CORS (shared AddPhotoAppCors, same order as Program.cs)", async () =>
    {
        Task<HttpResponseMessage> Preflight(string url, string origin, string method, string? requestHeaders = null)
        {
            var headers = new Dictionary<string, string> { ["Origin"] = origin, ["Access-Control-Request-Method"] = method };
            if (requestHeaders is not null) headers["Access-Control-Request-Headers"] = requestHeaders;
            return Send(HttpMethod.Options, url, headers: headers);
        }
        var allowed = await Preflight("/api/auth/external/providers", Frontend, "GET", "content-type");
        Check("external endpoint, frontend origin, allowed method and header: credentials allowed",
            Header(allowed, "Access-Control-Allow-Origin") == Frontend && Header(allowed, "Access-Control-Allow-Credentials") == "true", Cors(allowed));
        var evil = await Preflight("/api/auth/external/providers", "http://evil.example", "GET", "content-type");
        Check("external endpoint, disallowed origin: no CORS headers",
            Header(evil, "Access-Control-Allow-Origin") == "(none)" && Header(evil, "Access-Control-Allow-Credentials") == "(none)", Cors(evil));
        // A browser sends the request only if the origin is echoed AND the header (or method) is listed.
        bool BrowserAllows(HttpResponseMessage r, string listHeader, string value) =>
            Header(r, "Access-Control-Allow-Origin") == Frontend
            && Header(r, listHeader).Split(',').Select(x => x.Trim()).Contains(value, StringComparer.OrdinalIgnoreCase);
        var authorization = await Preflight("/api/auth/external/providers", Frontend, "GET", "authorization");
        Check("external endpoint, frontend origin, Authorization header: the browser is not allowed to send it",
            !BrowserAllows(authorization, "Access-Control-Allow-Headers", "authorization"), Cors(authorization));
        // The credentialed policy on a test endpoint that accepts every method, so only the policy decides.
        var post = await Preflight("/api/auth/external/harness-any", Frontend, "POST", "content-type");
        Check("credentialed policy, frontend origin, POST with Content-Type: allowed with credentials",
            BrowserAllows(post, "Access-Control-Allow-Methods", "POST") && BrowserAllows(post, "Access-Control-Allow-Headers", "content-type")
            && Header(post, "Access-Control-Allow-Credentials") == "true", Cors(post));
        foreach (var method in new[] { "DELETE", "PUT", "PATCH" })
        {
            var denied = await Preflight("/api/auth/external/harness-any", Frontend, method, "content-type");
            Check($"credentialed policy, frontend origin, {method}: the browser is not allowed to send it",
                !BrowserAllows(denied, "Access-Control-Allow-Methods", method), Cors(denied));
        }
        var evilPost = await Preflight("/api/auth/external/harness-any", "http://evil.example", "POST", "content-type");
        Check("credentialed policy, disallowed origin, POST: no CORS headers",
            Header(evilPost, "Access-Control-Allow-Origin") == "(none)" && Header(evilPost, "Access-Control-Allow-Credentials") == "(none)", Cors(evilPost));
        var normal = await Send(HttpMethod.Get, "/api/auth/external/providers", headers: new() { ["Origin"] = Frontend });
        Check("external GET from the frontend: allow-origin is the frontend, credentials allowed",
            Header(normal, "Access-Control-Allow-Origin") == Frontend && Header(normal, "Access-Control-Allow-Credentials") == "true", Cors(normal));
        // The default Frontend policy now allows credentials (the browser session cookie), still only for the frontend.
        var protectedPreflight = await Preflight("/harness/protected", Frontend, "GET", "authorization");
        Check("other endpoint (default Frontend policy), frontend origin: allowed with credentials (session cookie)",
            Header(protectedPreflight, "Access-Control-Allow-Origin") == Frontend && Header(protectedPreflight, "Access-Control-Allow-Credentials") == "true", Cors(protectedPreflight));
        foreach (var origin in new[] { "http://evil.example", "http://localhost:5174", "https://localhost:5173", "null" })
        {
            var other = await Preflight("/harness/change", origin, "POST", "content-type");
            Check($"default Frontend policy, origin {origin}: no CORS headers, no credentials",
                Header(other, "Access-Control-Allow-Origin") == "(none)" && Header(other, "Access-Control-Allow-Credentials") == "(none)", Cors(other));
        }
        foreach (var method in new[] { "POST", "PUT", "PATCH", "DELETE" })
        {
            var change = await Preflight("/harness/change", Frontend, method, "content-type");
            Check($"default Frontend policy, frontend origin, {method}: allowed with credentials",
                BrowserAllows(change, "Access-Control-Allow-Methods", method) && Header(change, "Access-Control-Allow-Credentials") == "true", Cors(change));
        }
        var exposed = await Send(HttpMethod.Get, "/harness/protected", headers: new() { ["Origin"] = Frontend });
        Check("default Frontend policy still exposes Content-Disposition, origin is never *",
            Header(exposed, "Access-Control-Expose-Headers").Contains("Content-Disposition") && Header(exposed, "Access-Control-Allow-Origin") == Frontend, Cors(exposed));
    });

    // =====================================================================================
    await Run("Browser session cookie: issuing, attributes and scheme selection", async () =>
    {
        var issued = await Get("/harness/session/User");
        var setCookie = SetCookie(issued, "PhotoApp.Session");
        userSession = CookiePair(issued, "PhotoApp.Session");
        adminSession = CookiePair(await Get("/harness/session/Admin"), "PhotoApp.Session");
        Check("session cookies were issued", userSession.Length > 40 && adminSession.Length > 40, $"{(int)issued.StatusCode} {setCookie.Split(';')[0].Length}");
        bool Has(string attribute) => setCookie.Split(';').Any(part => part.Trim().Equals(attribute, StringComparison.OrdinalIgnoreCase));
        Check("Set-Cookie: path=/, httponly, samesite=strict", Has("path=/") && Has("httponly") && Has("samesite=strict"), setCookie);
        Check("Set-Cookie: secure (this test server runs as Production)", Has("secure"), setCookie);
        Check("Set-Cookie: no Domain (host-only) and no expiry date (ends when the browser closes)",
            !setCookie.Contains("domain=", StringComparison.OrdinalIgnoreCase) && !setCookie.Contains("expires=", StringComparison.OrdinalIgnoreCase)
            && !setCookie.Contains("max-age", StringComparison.OrdinalIgnoreCase), setCookie);
        Check("the cookie value is encrypted by Data Protection (no readable claims)", userSession.Split('=', 2)[1].StartsWith("CfDJ8") && !userSession.Contains("harness-user"));

        Check("session cookie on a protected endpoint: 200", (await Get("/harness/protected", cookieHeader: userSession)).StatusCode == HttpStatusCode.OK);
        Check("admin session cookie on an admin endpoint: 200", (await Get("/harness/admin", cookieHeader: adminSession)).StatusCode == HttpStatusCode.OK);
        var forbidden = await Get("/harness/admin", cookieHeader: userSession);
        Check("user session cookie on an admin endpoint: 403 without redirect", forbidden.StatusCode == HttpStatusCode.Forbidden && forbidden.Headers.Location is null, $"{(int)forbidden.StatusCode} {forbidden.Headers.Location}");
        var anonymous = await Get("/harness/protected");
        Check("no cookie and no token: 401 with the bearer challenge, no redirect (unchanged)",
            anonymous.StatusCode == HttpStatusCode.Unauthorized && anonymous.Headers.Location is null && anonymous.Headers.WwwAuthenticate.ToString() == "Bearer");

        Check("bearer has priority: a user token with an admin session cookie on an admin endpoint is 403",
            (await Get("/harness/admin", userToken, adminSession)).StatusCode == HttpStatusCode.Forbidden);
        Check("bearer has priority: an admin token with a user session cookie on an admin endpoint is 200",
            (await Get("/harness/admin", adminToken, userSession)).StatusCode == HttpStatusCode.OK);
        var invalidBearer = await Get("/harness/admin", "not-a-real-token", adminSession);
        Check("an invalid bearer token with a valid admin session cookie: 401, no fallback to the cookie",
            invalidBearer.StatusCode == HttpStatusCode.Unauthorized && invalidBearer.Headers.WwwAuthenticate.ToString() == "Bearer", $"{(int)invalidBearer.StatusCode}");
        var basic = await Send(HttpMethod.Get, "/harness/protected", cookieHeader: adminSession, headers: new() { ["Authorization"] = "Basic eDp5" });
        Check("another Authorization scheme with a valid session cookie: 401, no fallback to the cookie", basic.StatusCode == HttpStatusCode.Unauthorized, $"{(int)basic.StatusCode}");

        var value = userSession.Split('=', 2)[1];
        var tampered = "PhotoApp.Session=" + value[..^4] + (value.EndsWith("AAAA") ? "BBBB" : "AAAA");
        Check("a changed session cookie is rejected (401)", (await Get("/harness/protected", cookieHeader: tampered)).StatusCode == HttpStatusCode.Unauthorized);
        var expired = CookiePair(await Get("/harness/session/User?expired=true"), "PhotoApp.Session");
        Check("an expired session ticket is rejected by the server (401)", expired.Length > 40 && (await Get("/harness/protected", cookieHeader: expired)).StatusCode == HttpStatusCode.Unauthorized);

        // The two cookies are protected for different purposes, so neither can stand in for the other.
        Check("the session cookie never authenticates the external sign-in scheme",
            (await Get("/api/auth/external/harness-requires-cookie", cookieHeader: userSession)).StatusCode == HttpStatusCode.Unauthorized
            && (await Get("/api/auth/external/harness-read", cookieHeader: "PhotoApp.External=" + value)).StatusCode == HttpStatusCode.Unauthorized);
        if (haveCookie)
        {
            Check("an external cookie value renamed to PhotoApp.Session is rejected (401)",
                (await Get("/harness/protected", cookieHeader: "PhotoApp.Session=" + adminCookie.Split('=', 2)[1])).StatusCode == HttpStatusCode.Unauthorized);
        }
    });

    // =====================================================================================
    await Run("Browser session cookie: 8-hour sliding expiry (session clock)", async () =>
    {
        var first = CookiePair(await Get("/harness/session/User"), "PhotoApp.Session");
        sessionClock.Advance(TimeSpan.FromHours(3));
        var early = await Get("/harness/protected", cookieHeader: first);
        Check("after 3 hours: still valid, not renewed yet", early.StatusCode == HttpStatusCode.OK && SetCookie(early, "PhotoApp.Session") == "", SetCookie(early, "PhotoApp.Session"));
        sessionClock.Advance(TimeSpan.FromHours(2));
        var renewedAnswer = await Get("/harness/protected", cookieHeader: first);
        var renewed = CookiePair(renewedAnswer, "PhotoApp.Session");
        Check("after 5 hours (more than half): valid and renewed with a new cookie", renewedAnswer.StatusCode == HttpStatusCode.OK && renewed.Length > 40 && renewed != first);
        sessionClock.Advance(TimeSpan.FromHours(7));
        Check("12 hours after sign-in: the first cookie has expired (401)", (await Get("/harness/protected", cookieHeader: first)).StatusCode == HttpStatusCode.Unauthorized);
        var stillUsed = await Get("/harness/protected", cookieHeader: renewed);
        var latest = CookiePair(stillUsed, "PhotoApp.Session");
        Check("... while the renewed cookie, used 7 hours later, is still valid (sliding)", stillUsed.StatusCode == HttpStatusCode.OK && latest.Length > 40);
        sessionClock.Advance(TimeSpan.FromHours(8) + TimeSpan.FromMinutes(1));
        Check("8 hours and 1 minute without any use: expired (401)", (await Get("/harness/protected", cookieHeader: latest)).StatusCode == HttpStatusCode.Unauthorized);
    });

    // =====================================================================================
    await Run("CSRF: change requests with the session cookie need the exact frontend Origin", async () =>
    {
        async Task<(int Status, string Body, HttpResponseMessage Response)> Change(string method, string? origin, string? cookie,
            string? authorization = null, string url = "/harness/change", HttpContent? content = null)
        {
            var request = new HttpRequestMessage(new HttpMethod(method), url) { Content = content };
            if (origin is not null) request.Headers.TryAddWithoutValidation("Origin", origin);
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
            var response = await http.SendAsync(request);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(), response);
        }
        bool Refused((int Status, string Body, HttpResponseMessage Response) r) => r.Status == 403 && r.Body == SessionOriginGuard.RefusedMessage;
        string Describe((int Status, string Body, HttpResponseMessage Response) r) => $"{r.Status} {r.Body}";

        var before = changes;
        foreach (var method in new[] { "POST", "PUT", "PATCH", "DELETE" })
        {
            var r = await Change(method, null, userSession);
            Check($"{method} with the session cookie and no Origin: 403", Refused(r), Describe(r));
        }
        foreach (var origin in new[] { "null", "http://evil.example", Frontend + "/", "HTTP://LOCALHOST:5173", "http://localhost:5174", "https://localhost:5173",
                     "http://127.0.0.1:5173", Frontend + ".evil.example", Frontend + ", http://evil.example", "" })
        {
            var r = await Change("POST", origin, userSession);
            Check($"POST with the session cookie and Origin '{origin}': 403", Refused(r), Describe(r));
        }
        var twoOrigins = new HttpRequestMessage(HttpMethod.Post, "/harness/change");
        twoOrigins.Headers.TryAddWithoutValidation("Origin", new[] { Frontend, Frontend });
        twoOrigins.Headers.Add("Cookie", userSession);
        var twoAnswer = await http.SendAsync(twoOrigins);
        Check("POST with the session cookie and the Origin header twice: 403", (int)twoAnswer.StatusCode == 403, $"{(int)twoAnswer.StatusCode}");
        var multipart = new MultipartFormDataContent { { new ByteArrayContent([1, 2, 3]), "File", "photo.png" }, { new StringContent("csrf"), "Description" } };
        var upload = await Change("POST", null, userSession, url: "/harness/upload", content: multipart);
        Check("multipart upload (a form another site can send without a preflight) with the session cookie and no Origin: 403", Refused(upload), Describe(upload));
        var plain = await Change("POST", "http://evil.example", userSession, content: new StringContent("x=1", System.Text.Encoding.UTF8, "application/x-www-form-urlencoded"));
        Check("a plain form POST from another site with the session cookie: 403", Refused(plain), Describe(plain));
        var withBadBearer = await Change("POST", null, userSession, authorization: "Bearer not-a-real-token");
        Check("an invalid bearer token does not bypass the check: session cookie, no Origin, 403", Refused(withBadBearer), Describe(withBadBearer));
        var withBasic = await Change("POST", null, userSession, authorization: "Basic eDp5");
        Check("another Authorization scheme does not bypass the check: 403", Refused(withBasic), Describe(withBasic));
        var expiredCookie = CookiePair(await Get("/harness/session/User?expired=true"), "PhotoApp.Session");
        var withExpired = await Change("DELETE", null, expiredCookie);
        Check("an expired session cookie is still a session cookie: no Origin, 403", Refused(withExpired), Describe(withExpired));
        var askNoOrigin = await Change("POST", null, null, url: "/harness/change?useCookies=true");
        var askFalse = await Change("POST", null, null, url: "/harness/change?useCookies=false");
        var askEvil = await Change("POST", "http://evil.example", null, url: "/harness/change?useCookies=true");
        Check("a request for a new session (?useCookies=..., any value) without the frontend Origin: 403, also without a cookie",
            Refused(askNoOrigin) && Refused(askFalse) && Refused(askEvil), $"{Describe(askNoOrigin)} | {Describe(askFalse)} | {Describe(askEvil)}");
        Check("every refused request above never reached the endpoint (nothing changed)", changes == before, $"{changes - before} calls");

        foreach (var method in new[] { "POST", "PUT", "PATCH", "DELETE" })
        {
            var r = await Change(method, Frontend, userSession);
            Check($"{method} with the session cookie and the exact frontend Origin: allowed", r.Status == 200 && r.Body == "changed", Describe(r));
        }
        var goodUpload = await Change("POST", Frontend, userSession, url: "/harness/upload",
            content: new MultipartFormDataContent { { new ByteArrayContent([1, 2, 3]), "File", "photo.png" } });
        Check("multipart upload with the session cookie and the frontend Origin: allowed", goodUpload.Status == 200 && goodUpload.Body == "1", Describe(goodUpload));
        var askGood = await Change("POST", Frontend, null, url: "/harness/change?useCookies=true");
        Check("a request for a new session with the frontend Origin: allowed", askGood.Status == 200, Describe(askGood));
        Check("a valid bearer token with the session cookie and no Origin: allowed (the cookie is not used)",
            (await Change("POST", null, userSession, authorization: $"Bearer {userToken}")).Status == 200);
        Check("a bearer token without a cookie and no Origin: allowed (unchanged for API clients)", (await Change("PUT", null, null, authorization: $"Bearer {userToken}")).Status == 200);
        Check("no cookie, no token, no Origin: not refused by the guard (anonymous requests such as registration are unchanged)", (await Change("POST", null, null)).Status == 200);
        // A fresh session: the sliding-expiry section has moved the session clock past the first cookies' lifetime.
        var freshSession = CookiePair(await Get("/harness/session/User"), "PhotoApp.Session");
        Check("GET with the session cookie and no Origin: allowed (safe method)", (await Get("/harness/protected", cookieHeader: freshSession)).StatusCode == HttpStatusCode.OK);
        Check("allowed requests reached the endpoint", changes == before + 9, $"{changes - before} calls");

        // Real endpoints. This harness has no database, so a request that got past the guard would fail differently.
        var loginNoOrigin = await Change("POST", null, null, url: "/api/auth/login?useCookies=true", content: JsonContent.Create(new { email = "victim@test.local", password = "Test1234" }));
        var loginEvil = await Change("POST", "http://evil.example", null, url: "/api/auth/login?useCookies=true", content: JsonContent.Create(new { email = "victim@test.local", password = "Test1234" }));
        Check("login CSRF: POST /api/auth/login?useCookies=true without or with another Origin is refused before the controller (403)",
            Refused(loginNoOrigin) && Refused(loginEvil), $"{Describe(loginNoOrigin)} | {Describe(loginEvil)}");
        Check("... and no session cookie is set", SetCookie(loginNoOrigin.Response, "PhotoApp.Session") == "" && SetCookie(loginEvil.Response, "PhotoApp.Session") == "");
        foreach (var endpoint in new[] { "complete", "register", "link" })
        {
            var r = await Change("POST", null, null, url: $"/api/auth/external/{endpoint}?useCookies=true", content: JsonContent.Create(new { }));
            Check($"external {endpoint}?useCookies=true without Origin: refused by the session guard (403)", Refused(r), Describe(r));
            foreach (var bad in new[] { "maybe", "", "1", "true&useCookies=true" })
            {
                var invalid = await Change("POST", Frontend, null, url: $"/api/auth/external/{endpoint}?useCookies={bad}", content: JsonContent.Create(new { }));
                Check($"external {endpoint}?useCookies={bad}: 400 invalidRequest before the external cookie is read, no session cookie",
                    invalid.Status == 400 && invalid.Body.Contains("invalidRequest") && SetCookie(invalid.Response, "PhotoApp.Session") == "", Describe(invalid));
            }
        }
        foreach (var bad in new[] { "maybe", "", "true&useCookies=false" })
        {
            var invalidLogin = await Change("POST", Frontend, null, url: $"/api/auth/login?useCookies={bad}", content: JsonContent.Create(new { email = "victim@test.local", password = "Test1234" }));
            Check($"login?useCookies={bad}: 400 before any sign-in (no database is touched), no session cookie",
                invalidLogin.Status == 400 && invalidLogin.Body == "useCookies must be true or false." && SetCookie(invalidLogin.Response, "PhotoApp.Session") == "", Describe(invalidLogin));
        }
    });

    // =====================================================================================
    await Run("Logout (real AuthController): CSRF, cookie removal, activity", async () =>
    {
        var logoutSession = CookiePair(await Get("/harness/session/User"), "PhotoApp.Session");
        foreach (var origin in new[] { (string?)null, "http://evil.example", "null" })
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout");
            if (origin is not null) request.Headers.TryAddWithoutValidation("Origin", origin);
            request.Headers.Add("Cookie", logoutSession);
            var refused = await http.SendAsync(request);
            Check($"logout with Origin '{origin ?? "(none)"}': 403 and the cookie is not touched",
                (int)refused.StatusCode == 403 && SetCookie(refused, "PhotoApp.Session") == "", $"{(int)refused.StatusCode} {SetCookie(refused, "PhotoApp.Session")}");
        }
        var count = recorder.Events.Count;
        var logout = await Send(HttpMethod.Post, "/api/auth/logout", cookieHeader: logoutSession, headers: new() { ["Origin"] = Frontend });
        var deleted = SetCookie(logout, "PhotoApp.Session");
        Check("logout from the frontend: 204", logout.StatusCode == HttpStatusCode.NoContent, $"{(int)logout.StatusCode}");
        Check("logout deletes the session cookie in the browser (empty value, expiry in 1970, same path and flags)",
            deleted.StartsWith("PhotoApp.Session=;") && deleted.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase)
            && deleted.Contains("path=/") && deleted.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase), deleted);
        Check("logout answer is not cacheable", logout.Headers.CacheControl?.NoStore == true);
        await Task.Delay(200);
        var logoutEvent = recorder.Events.Skip(count).LastOrDefault(e => e.Action == ActivityActions.AuthLogout);
        Check("activity auth.logout: 204, successful, the user of the session",
            logoutEvent is { StatusCode: 204, IsSuccessful: true, UserId: "harness-user", ActorRole: ActorRoles.User }, logoutEvent is null ? "(none)" : $"{logoutEvent.StatusCode} {logoutEvent.UserId} {logoutEvent.ActorRole}");
        var noSession = await Send(HttpMethod.Post, "/api/auth/logout", headers: new() { ["Origin"] = Frontend });
        await Task.Delay(200);
        var noSessionEvent = recorder.Events.LastOrDefault(e => e.Action == ActivityActions.AuthLogout);
        Check("logout without a session: 204, logged as anonymous with 'No active session'",
            noSession.StatusCode == HttpStatusCode.NoContent && noSessionEvent is { UserId: null, Details: "No active session" }, $"{(int)noSession.StatusCode} {noSessionEvent?.Details}");
        Check("logout with GET is not possible (only POST)", (await Get("/api/auth/logout", cookieHeader: logoutSession)).StatusCode == HttpStatusCode.MethodNotAllowed);
        // A stateless cookie cannot be revoked on the server: deleting it in the browser does not stop a copy of it.
        Check("documented limitation: a COPY of the cookie made before logout still works until it expires",
            (await Get("/harness/protected", cookieHeader: logoutSession)).StatusCode == HttpStatusCode.OK);
    });

    // =====================================================================================
    await Run("No session cookie, bearer token or ticket in the application log", async () =>
    {
        var values = new[] { userSession, adminSession }.Where(v => v.Length > 0).Select(v => v.Split('=', 2)[1])
            .Concat(new[] { userToken, adminToken }.Where(v => v.Length > 0)).ToList();
        var entries = hostLogs.Entries.ToList();
        Check("the host logged something (the capture works)", entries.Count > 50, entries.Count.ToString());
        Check("no log entry, at any level, contains a session cookie or bearer token value",
            values.Count == 4 && !entries.Any(entry => values.Any(value => entry.Contains(value))), $"{values.Count} values");
        Check("no log entry contains a Cookie, Set-Cookie or Authorization header value",
            !entries.Any(e => e.Contains("PhotoApp.Session=") || e.Contains("Bearer CfDJ8") || e.Contains("Basic eDp5")));
    });

    // =====================================================================================
    await Run("OAuth callbacks fail safely (nothing is sent to Google or GitHub)", async () =>
    {
        foreach (var (provider, path) in new[] { ("Google", "signin-google"), ("GitHub", "signin-github") })
        {
            var forged = await Get($"/api/auth/external/{path}?code=forged-code&state=forged-state", cookieHeader: adminCookie);
            Check($"{provider}: forged state redirects only to the frontend with externalLogin=failed",
                forged.StatusCode == HttpStatusCode.Redirect && forged.Headers.Location?.ToString() == $"{Frontend}/?externalLogin=failed", $"{(int)forged.StatusCode} {forged.Headers.Location}");
            Check($"{provider}: a forged callback (no attempt of this browser) leaves the external cookie alone",
                SetCookie(forged, "PhotoApp.External") == "" && SetCookie(forged, ExternalSignInAttempts.CookieName) == "", SetCookie(forged, "PhotoApp.External"));
            var noState = await Get($"/api/auth/external/{path}?error=access_denied");
            Check($"{provider}: a callback without state is a failure, not a sign-in", noState.Headers.Location?.ToString() == $"{Frontend}/?externalLogin=failed", $"{(int)noState.StatusCode} {noState.Headers.Location}");
        }
        Check("no request was sent to a provider so far", blocked.Requests.Count == 0, string.Join(" ", blocked.Requests.Select(r => r.Uri)));
    });

    // A real challenge, which is only possible in this harness (the API has no start endpoint yet).
    foreach (var (provider, path, authorize) in new[] { ("Google", "signin-google", "https://accounts.google.com/o/oauth2/v2/auth"), ("GitHub", "signin-github", "https://github.com/login/oauth/authorize") })
    {
        await Run($"{provider}: challenge, PKCE, cancel, token exchange (offline)", async () =>
        {
            var challenge = await Get($"/harness/challenge/{provider}");
            var location = challenge.Headers.Location?.ToString() ?? "";
            Check($"{provider}: challenge redirects to the provider's HTTPS authorize page", challenge.StatusCode == HttpStatusCode.Redirect && location.StartsWith(authorize + "?"), $"{(int)challenge.StatusCode} {location.Split('?')[0]}");
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(location.Contains('?') ? location[location.IndexOf('?')..] : "");
            Check($"{provider}: PKCE S256 code challenge is sent", query["code_challenge_method"] == "S256" && query["code_challenge"].ToString().Length >= 43);
            Check($"{provider}: state is sent", query["state"].ToString().Length > 20);
            Check($"{provider}: redirect_uri is the fixed callback", query["redirect_uri"] == $"{baseUrl}/api/auth/external/{path}", query["redirect_uri"].ToString());
            Check($"{provider}: the client secret is not in the URL", !location.Contains(FakeSecret));
            var correlation = challenge.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies.Where(v => v.StartsWith(".AspNetCore.Correlation.")).ToArray() : [];
            Check($"{provider}: an HttpOnly correlation cookie limited to the callback path is set",
                correlation.Length == 1 && correlation[0].Contains("httponly", StringComparison.OrdinalIgnoreCase)
                && correlation[0].Contains($"path=/api/auth/external/{path}", StringComparison.OrdinalIgnoreCase), correlation.FirstOrDefault() ?? "(none)");
            var attemptCookie = SetCookie(challenge, ExternalSignInAttempts.CookieName);
            Check($"{provider}: an HttpOnly, SameSite=Lax attempt cookie limited to the external sign-in paths is set",
                attemptCookie.Contains("httponly", StringComparison.OrdinalIgnoreCase) && attemptCookie.Contains("samesite=lax", StringComparison.OrdinalIgnoreCase)
                && attemptCookie.Contains("path=/api/auth/external", StringComparison.OrdinalIgnoreCase), attemptCookie);
            var attemptPair = CookiePair(challenge, ExternalSignInAttempts.CookieName);
            var correlationPair = correlation.Length == 1 ? $"{correlation[0].Split(';')[0]}; {attemptPair}" : "";
            var correlationName = correlationPair.Split('=')[0];
            var state = Uri.EscapeDataString(query["state"].ToString());

            var denied = await Get($"/api/auth/external/{path}?error=access_denied&state={state}", cookieHeader: string.Join("; ", new[] { correlationPair, adminCookie }.Where(c => c != "")));
            Check($"{provider}: cancelling on the provider page redirects to the frontend with externalLogin=cancelled",
                denied.Headers.Location?.ToString() == $"{Frontend}/?externalLogin=cancelled", $"{(int)denied.StatusCode} {denied.Headers.Location}");
            Check($"{provider}: cancelling clears the external cookie", SetCookie(denied, "PhotoApp.External").Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase), SetCookie(denied, "PhotoApp.External"));

            var noCorrelation = await Get($"/api/auth/external/{path}?code=some-code&state={state}");
            Check($"{provider}: valid state without the correlation cookie fails (login CSRF protection)",
                noCorrelation.Headers.Location?.ToString() == $"{Frontend}/?externalLogin=failed", $"{(int)noCorrelation.StatusCode} {noCorrelation.Headers.Location}");
            var before = blocked.Requests.Count;
            Check($"{provider}: and nothing was sent to the provider", blocked.Requests.Count == before && before == (provider == "Google" ? 0 : 1));

            var exchange = await Get($"/api/auth/external/{path}?code=some-code&state={state}", cookieHeader: correlationPair);
            var tokenRequest = blocked.Requests.Skip(before).FirstOrDefault();
            Check($"{provider}: a code with valid state and cookie leads to exactly one token request, stopped in this process",
                blocked.Requests.Count == before + 1 && tokenRequest is not null && tokenRequest.Uri.StartsWith("https://"), string.Join(" ", blocked.Requests.Skip(before).Select(r => r.Uri)));
            Check($"{provider}: the token request carries the PKCE code_verifier", tokenRequest?.HasCodeVerifier == true);
            Check($"{provider}: the rejected token exchange ends as failed, not signed in",
                exchange.Headers.Location?.ToString() == $"{Frontend}/?externalLogin=failed" && CookiePair(exchange, "PhotoApp.External") is "" or "PhotoApp.External=",
                $"{(int)exchange.StatusCode} {exchange.Headers.Location} {SetCookie(exchange, "PhotoApp.External")}");
            Check($"{provider}: the callback deletes the correlation cookie",
                correlationName != "" && SetCookie(exchange, correlationName).Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase), SetCookie(exchange, correlationName));

            var replay = await Get($"/api/auth/external/{path}?code=some-code&state={state}");
            Check($"{provider}: replaying the callback without the (now deleted) correlation cookie fails", replay.Headers.Location?.ToString() == $"{Frontend}/?externalLogin=failed");
        });
    }
    Check("every provider request went to the blocking handler (2 token requests, nothing else)", blocked.Requests.Count == 2, string.Join(" ", blocked.Requests.Select(r => r.Uri)));

    // =====================================================================================
    // The whole callback, offline: the fake provider now answers like Google and GitHub would.
    const string TokenJson = $$"""{"access_token":"{{FakeAccessToken}}","token_type":"Bearer","expires_in":3600}""";
    blocked.Answer("https://oauth2.googleapis.com/token", TokenJson);
    blocked.Answer("https://www.googleapis.com/oauth2/v3/userinfo", """{"sub":"109876543210","email":"ana@gmail.com","email_verified":true,"name":"Ana"}""");
    blocked.Answer("https://github.com/login/oauth/access_token", TokenJson);
    blocked.Answer(GitHubIdentityAdapter.UserEndpoint, GitHubUser);
    blocked.Answer(GitHubIdentityAdapter.EmailsEndpoint, GitHubEmails);
    var states = app.Services.GetRequiredService<ExternalAuthStateStore>();

    async Task<(HttpResponseMessage Callback, string Cookie)> SignIn(string provider, string path)
    {
        var challenge = await Get($"/harness/challenge/{provider}");
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(challenge.Headers.Location!.Query);
        var correlation = challenge.Headers.GetValues("Set-Cookie").First(v => v.StartsWith(".AspNetCore.Correlation.")).Split(';')[0] + "; " + CookiePair(challenge, ExternalSignInAttempts.CookieName);
        var callback = await Get($"/api/auth/external/{path}?code=fake-code&state={Uri.EscapeDataString(query["state"].ToString())}", cookieHeader: correlation);
        return (callback, CookiePair(callback, "PhotoApp.External"));
    }

    foreach (var (provider, path, expected) in new[]
    {
        ("Google", "signin-google", "Google|109876543210|ana@gmail.com|True|Ana"),
        ("GitHub", "signin-github", "GitHub|583231|octo@example.com|True|The Octocat"),
    })
    {
        await Run($"{provider}: full offline sign-in through the adapter into the external cookie", async () =>
        {
            var before = blocked.Requests.Count;
            var statesBefore = states.Count;
            var (callback, cookie) = await SignIn(provider, path);
            Check($"{provider}: the callback succeeds and redirects to the requested address", callback.StatusCode == HttpStatusCode.Redirect && callback.Headers.Location?.ToString() == "/harness/after",
                $"{(int)callback.StatusCode} {callback.Headers.Location}");
            Check($"{provider}: the external cookie is set", cookie.Length > 20, SetCookie(callback, "PhotoApp.External"));
            Check($"{provider}: one new single-use state was created", states.Count == statesBefore + 1, $"{statesBefore} -> {states.Count}");
            var sent = blocked.Requests.Skip(before).ToList();
            Check($"{provider}: provider requests after the token exchange carry the access token only as a Bearer header",
                sent.Skip(1).All(r => r.Authorization == $"Bearer {FakeAccessToken}" && !r.Uri.Contains(FakeAccessToken)) && sent.Count == (provider == "Google" ? 2 : 3),
                string.Join(" ", sent.Select(r => r.Uri)));
            var claims = await Get("/api/auth/external/harness-claims", cookieHeader: cookie);
            var body = await claims.Content.ReadAsStringAsync();
            var json = claims.StatusCode == HttpStatusCode.OK ? JsonDocument.Parse(body).RootElement : default;
            Check($"{provider}: the cookie holds the adapted identity", claims.StatusCode == HttpStatusCode.OK && json.GetProperty("identity").GetString() == expected, body);
            Check($"{provider}: the cookie holds only photoapp:external:* claims (no NameIdentifier, Name, Email or Role)",
                claims.StatusCode == HttpStatusCode.OK && json.GetProperty("types").EnumerateArray().All(t => t.GetString()!.StartsWith("photoapp:external:")), body);
            Check($"{provider}: its state is active", claims.StatusCode == HttpStatusCode.OK && json.GetProperty("stateActive").GetBoolean(), body);
            Check($"{provider}: no provider token is stored in the cookie (SaveTokens = false)", claims.StatusCode == HttpStatusCode.OK && json.GetProperty("tokens").GetInt32() == 0, body);
            foreach (var url in new[] { "/api/auth/me", "/api/admin/users", "/harness/protected" })
            {
                Check($"{provider}: this real external cookie does not authorize {url}", (await Get(url, cookieHeader: cookie)).StatusCode == HttpStatusCode.Unauthorized);
            }
        });
    }

    await Run("GitHub: an unusable /user answer ends the sign-in without a cookie or a state", async () =>
    {
        blocked.Answer(GitHubIdentityAdapter.UserEndpoint, """{"id":"not-a-number","login":"octocat"}""");
        var statesBefore = states.Count;
        var (callback, cookie) = await SignIn("GitHub", "signin-github");
        Check("the callback redirects to the frontend with externalLogin=failed", callback.Headers.Location?.ToString() == $"{Frontend}/?externalLogin=failed", $"{(int)callback.StatusCode} {callback.Headers.Location}");
        Check("no external cookie is set (only deleted)", cookie is "" or "PhotoApp.External=", SetCookie(callback, "PhotoApp.External"));
        Check("no state was created", states.Count == statesBefore);
    });

    // =====================================================================================
    // Step 9A.4: the real start endpoint and every POST check that happens before the database is used.
    // This harness has no database (its DbContext points to a host under .invalid that can never resolve), so a request
    // that reached ExternalLoginService would end in 500; none may.
    blocked.Answer(GitHubIdentityAdapter.UserEndpoint, GitHubUser);

    async Task<(HttpResponseMessage Callback, string Cookie)> SignInViaStart(string provider, string path, string startQuery = "")
    {
        var start = await Get($"/api/auth/external/{provider.ToLowerInvariant()}/start{startQuery}");
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(start.Headers.Location!.Query);
        var correlation = start.Headers.GetValues("Set-Cookie").First(v => v.StartsWith(".AspNetCore.Correlation.")).Split(';')[0] + "; " + CookiePair(start, ExternalSignInAttempts.CookieName);
        var callback = await Get($"/api/auth/external/{path}?code=fake-code&state={Uri.EscapeDataString(query["state"].ToString())}", cookieHeader: correlation);
        return (callback, CookiePair(callback, "PhotoApp.External"));
    }

    async Task<string> StateOf(string cookie)
    {
        var claims = await Get("/api/auth/external/harness-claims", cookieHeader: cookie);
        return claims.StatusCode == HttpStatusCode.OK ? JsonDocument.Parse(await claims.Content.ReadAsStringAsync()).RootElement.GetProperty("stateId").GetString() ?? "" : "";
    }

    Task<HttpResponseMessage> PostJson(string endpoint, string cookie, string body, string? origin = Frontend, string contentType = "application/json")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/auth/external/{endpoint}") { Content = new StringContent(body) };
        request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
        if (origin is not null) request.Headers.Add("Origin", origin);
        if (cookie != "") request.Headers.Add("Cookie", cookie);
        return http.SendAsync(request);
    }

    async Task<string> Outcome(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        try { return $"{(int)response.StatusCode}:{JsonDocument.Parse(body).RootElement.GetProperty("status").GetString()}"; }
        catch { return $"{(int)response.StatusCode}:{body}"; }
    }

    bool Deleted(HttpResponseMessage response) => SetCookie(response, "PhotoApp.External").Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase);
    bool CookieLeftAlone(HttpResponseMessage response) => SetCookie(response, "PhotoApp.External") == "";

    // Still active and not reserved: reserve it here and give it back.
    bool Untouched(string stateId)
    {
        var reservation = states.TryBegin(stateId);
        return reservation.Status == StateReservationStatus.Reserved && states.Release(stateId, reservation.Token!);
    }

    await Run("Start endpoint (real ExternalAuthController)", async () =>
    {
        foreach (var (name, authorize, path) in new[] { ("google", "https://accounts.google.com/o/oauth2/v2/auth", "signin-google"), ("GitHub", "https://github.com/login/oauth/authorize", "signin-github"), ("GITHUB", "https://github.com/login/oauth/authorize", "signin-github") })
        {
            var start = await Get($"/api/auth/external/{name}/start?returnUrl=http%3A%2F%2Fevil.example&redirect_uri=http%3A%2F%2Fevil.example");
            var location = start.Headers.Location?.ToString() ?? "";
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(location.Contains('?') ? location[location.IndexOf('?')..] : "");
            Check($"start {name}: 302 to the provider's authorize page, PKCE S256", start.StatusCode == HttpStatusCode.Redirect && location.StartsWith(authorize + "?") && query["code_challenge_method"] == "S256", $"{(int)start.StatusCode} {location.Split('?')[0]}");
            Check($"start {name}: the callback is the fixed one, whatever the browser adds", query["redirect_uri"] == $"{baseUrl}/api/auth/external/{path}", query["redirect_uri"].ToString());
            Check($"start {name}: not cacheable", start.Headers.CacheControl?.NoStore == true, start.Headers.CacheControl?.ToString() ?? "(none)");
        }
        foreach (var name in new[] { "facebook", "microsoft", "signin-google", "Identity.External", "Identity.Bearer", "Identity.Application", "PhotoApp.BearerOrSession", "Identity.TwoFactorRememberMe", "Cookies" })
        {
            Check($"start \"{name}\": 404", (await Get($"/api/auth/external/{name}/start")).StatusCode == HttpStatusCode.NotFound);
        }
        foreach (var (provider, path) in new[] { ("Google", "signin-google"), ("GitHub", "signin-github") })
        {
            var (callback, cookie) = await SignInViaStart(provider, path, "?returnUrl=http%3A%2F%2Fevil.example");
            Check($"{provider}: after the provider, the browser goes to exactly {Frontend}/?externalLogin=done (no code, state or token)",
                callback.StatusCode == HttpStatusCode.Redirect && callback.Headers.Location?.ToString() == $"{Frontend}/?externalLogin=done" && cookie.Length > 20,
                $"{(int)callback.StatusCode} {callback.Headers.Location}");
        }
    });

    await Run("External POST endpoints: every check before the database", async () =>
    {
        var (_, cookie) = await SignInViaStart("Google", "signin-google");
        var stateId = await StateOf(cookie);
        Check("a real external cookie and an active state to test with", cookie.Length > 20 && ExternalAuthStateStore.IsWellFormed(stateId));
        var answers = new List<HttpResponseMessage>();
        foreach (var endpoint in new[] { "complete", "register", "link" })
        {
            var valid = endpoint switch { "register" => "{\"package\":\"PRO\"}", "link" => "{\"password\":\"Test1234\"}", _ => "{}" };
            foreach (var (name, send, expected) in new (string, Func<Task<HttpResponseMessage>>, string)[]
            {
                ("no Origin", () => PostJson(endpoint, cookie, valid, origin: null), "403:invalidRequest"),
                ("another site's Origin", () => PostJson(endpoint, cookie, valid, origin: "http://evil.example"), "403:invalidRequest"),
                ("the string \"null\" as Origin", () => PostJson(endpoint, cookie, valid, origin: "null"), "403:invalidRequest"),
                ("text/plain", () => PostJson(endpoint, cookie, valid, contentType: "text/plain"), "415:invalidRequest"),
                ("multipart/form-data", () => PostJson(endpoint, cookie, valid, contentType: "multipart/form-data; boundary=x"), "415:invalidRequest"),
                ("malformed JSON", () => PostJson(endpoint, cookie, "{"), "400:invalidRequest"),
                ("empty body", () => PostJson(endpoint, cookie, ""), "400:invalidRequest"),
                ("an unknown property", () => PostJson(endpoint, cookie, "{\"provider\":\"GitHub\"}"), "400:invalidRequest"),
            })
            {
                var response = await send();
                answers.Add(response);
                var outcome = await Outcome(response);
                Check($"{endpoint}, {name}: {expected}, the cookie is left alone", outcome == expected && CookieLeftAlone(response), $"{outcome} {SetCookie(response, "PhotoApp.External")}");
            }
            Check($"{endpoint}: GET is not allowed (405)", (await Get($"/api/auth/external/{endpoint}", cookieHeader: cookie)).StatusCode == HttpStatusCode.MethodNotAllowed);
        }
        Check("after 24 refused requests the state is still active and was never reserved", Untouched(stateId));
        Check("refused answers are not cacheable", answers.All(a => a.Headers.CacheControl?.NoStore == true));

        foreach (var (name, header) in new[]
        {
            ("no cookie", ""),
            ("a forged cookie", "PhotoApp.External=CfDJ8-forged-value"),
            ("an expired cookie", CookiePair(await Get("/api/auth/external/harness-issue/User?expired=true"), "PhotoApp.External")),
            ("a valid cookie with application claims (NameIdentifier, Role) instead of photoapp:external:*", CookiePair(await Get("/api/auth/external/harness-issue/Admin"), "PhotoApp.External")),
        })
        {
            var response = await PostJson("complete", header, "{}");
            var outcome = await Outcome(response);
            Check($"{name}: 401 signInExpired and the cookie is deleted", outcome == "401:signInExpired" && Deleted(response), $"{outcome} {SetCookie(response, "PhotoApp.External")}");
        }

        // Another request holds the reservation: every endpoint answers 409 and touches neither the state nor the cookie.
        var held = states.TryBegin(stateId);
        foreach (var (endpoint, body) in new[] { ("complete", "{}"), ("register", "{\"package\":\"PRO\"}"), ("link", "{\"password\":\"Test1234\"}") })
        {
            var response = await PostJson(endpoint, cookie, body);
            var outcome = await Outcome(response);
            Check($"{endpoint} while another request holds the state: 409 inProgress, the cookie is left alone", outcome == "409:inProgress" && CookieLeftAlone(response), $"{outcome} {SetCookie(response, "PhotoApp.External")}");
        }
        Check("the holder's reservation is intact: it can still release it", held.Status == StateReservationStatus.Reserved && states.Release(stateId, held.Token!));

        // The state is gone (revoked by its holder): the cookie is useless and is deleted.
        var last = states.TryBegin(stateId);
        states.Revoke(stateId, last.Token!);
        var gone = await PostJson("register", cookie, "{\"package\":\"PRO\"}");
        var goneOutcome = await Outcome(gone);
        Check("a revoked state: 401 signInExpired and the cookie is deleted", goneOutcome == "401:signInExpired" && Deleted(gone), goneOutcome);
        Check("no request reached the database (none answered 500)", answers.All(a => a.StatusCode != HttpStatusCode.InternalServerError) && gone.StatusCode != HttpStatusCode.InternalServerError);
    });

    await Run("Activity events of external sign-in failures (Observer pattern)", async () =>
    {
        await Task.Delay(200);
        var events = recorder.Events.ToList();
        var failed = events.Where(e => e.Action == "auth.external_failed").ToList();
        Check("failed callbacks are published as auth.external_failed, anonymous and not successful",
            failed.Any(e => e.Details == "Provider Google; provider sign-in failed") && failed.Any(e => e.Details == "Provider GitHub; provider sign-in failed")
            && failed.All(e => e.UserId is null && e.ActorRole == "Anonymous" && !e.IsSuccessful && e.StatusCode == 302), string.Join(" | ", failed.Select(e => e.Details)));
        Check("cancelling on the provider page is published with its own text",
            failed.Any(e => e.Details == "Provider Google; cancelled on the provider's page") && failed.Any(e => e.Details == "Provider GitHub; cancelled on the provider's page"));
        var refused = events.Where(e => e.Action == "auth.external_login" && e.Details == "Refused request: WrongOrigin").ToList();
        Check("refused requests are published under their endpoint's action, not successful", refused.Count > 0 && refused.All(e => !e.IsSuccessful && e.StatusCode == 403 && e.UserId is null));
        Check("in-progress and expired answers are published as not successful",
            events.Any(e => e.Action == "auth.external_register" && e.StatusCode == 409 && !e.IsSuccessful && e.Details == "Provider Google; another request is in progress")
            && events.Any(e => e.Action == "auth.external_register" && e.StatusCode == 401 && e.Details == "Provider Google; sign-in already used or expired"));
        var text = string.Join("\n", events.Select(e => $"{e.Details} {e.TargetId} {e.UserId}"));
        Check("no activity contains the fake access token, code, client secret, an email or a provider key",
            !text.Contains(FakeAccessToken) && !text.Contains("fake-code") && !text.Contains(FakeSecret) && !text.Contains('@') && !text.Contains("109876543210") && !text.Contains("583231"), text);
    });

    await Run("CORS for the external POST endpoints", async () =>
    {
        foreach (var endpoint in new[] { "complete", "register", "link" })
        {
            var preflight = await Send(HttpMethod.Options, $"/api/auth/external/{endpoint}", headers: new() { ["Origin"] = Frontend, ["Access-Control-Request-Method"] = "POST", ["Access-Control-Request-Headers"] = "content-type" });
            Check($"{endpoint}: the frontend may POST JSON with the cookie (credentials)",
                Header(preflight, "Access-Control-Allow-Origin") == Frontend && Header(preflight, "Access-Control-Allow-Credentials") == "true"
                && Header(preflight, "Access-Control-Allow-Methods").Contains("POST") && Header(preflight, "Access-Control-Allow-Headers").Contains("Content-Type", StringComparison.OrdinalIgnoreCase), Cors(preflight));
            var evilPreflight = await Send(HttpMethod.Options, $"/api/auth/external/{endpoint}", headers: new() { ["Origin"] = "http://evil.example", ["Access-Control-Request-Method"] = "POST", ["Access-Control-Request-Headers"] = "content-type" });
            Check($"{endpoint}: another site gets no CORS permission", Header(evilPreflight, "Access-Control-Allow-Origin") == "(none)" && Header(evilPreflight, "Access-Control-Allow-Credentials") == "(none)", Cors(evilPreflight));
        }
    });

    Check("every request in this harness went to the fake provider, none to the network", blocked.Requests.All(r => r.Uri.StartsWith("https://")));
}
finally
{
    await app.StopAsync();
}

Console.WriteLine($"\n{pass} passed, {fail} failed");
return fail == 0 ? 0 : 1;

// Stands in for Google and GitHub: answers only what a test configured, 400 for anything else, and never uses
// the network. It records the address, the Authorization and Accept headers (fake values only) and whether a
// PKCE verifier was sent. Bodies are not recorded or printed.
class FakeProvider : HttpMessageHandler
{
    private readonly Dictionary<string, object> _answers = new();
    public List<ProviderRequest> Requests { get; } = new();

    // body string = 200 with that body, HttpStatusCode = that status, Exception = thrown
    public void Answer(string url, object answer) { lock (_answers) _answers[url] = answer; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var url = request.RequestUri?.GetLeftPart(UriPartial.Path) ?? "";
        lock (Requests) Requests.Add(new ProviderRequest(url, body.Contains("code_verifier="), request.Headers.Authorization?.ToString() ?? "", request.Headers.Accept.ToString()));
        object? answer;
        lock (_answers) _answers.TryGetValue(url, out answer);
        return answer switch
        {
            string text => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text, System.Text.Encoding.UTF8, "application/json") },
            HttpStatusCode status => new HttpResponseMessage(status) { Content = new StringContent("{\"message\":\"fake error\"}") },
            Exception error => throw error,
            _ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"blocked_by_harness\"}") },
        };
    }
}

record ProviderRequest(string Uri, bool HasCodeVerifier, string Authorization, string Accept);

class RecordingObserver : IActivityObserver
{
    public System.Collections.Concurrent.ConcurrentQueue<ActivityEvent> Events { get; } = new();
    public Task OnActivityAsync(ActivityEvent activity) { Events.Enqueue(activity); return Task.CompletedTask; }
}

// An adapter with a fixed answer, to test the client's checks.
class FixedAdapter(string provider, ExternalIdentity identity) : IExternalIdentityAdapter
{
    public string Provider => provider;
    public Task<ExternalIdentity> GetIdentityAsync(OAuthCreatingTicketContext context) => Task.FromResult(identity);
}

class ManualClock(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

// Everything a log provider can see: the formatted message, the structured values, the exception and the scopes.
class FullLogCapture : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider? _scopes;
    public System.Collections.Concurrent.ConcurrentQueue<string> Entries { get; } = new();
    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;
    public ILogger CreateLogger(string category) => new Logger(this, category);
    public void Dispose() { }

    private sealed class Logger(FullLogCapture owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner._scopes?.Push(state);
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = new System.Text.StringBuilder($"{logLevel} {category}: {formatter(state, exception)}");
            if (state is IEnumerable<KeyValuePair<string, object?>> values) foreach (var (k, v) in values) text.Append($" | {k}={v}");
            if (exception is not null) text.Append(" | exception: ").Append(exception);
            owner._scopes?.ForEachScope((scope, sb) =>
            {
                sb.Append(" | scope: ").Append(scope);
                if (scope is IEnumerable<KeyValuePair<string, object>> pairs) foreach (var (k, v) in pairs) sb.Append($" {k}={v}");
            }, text);
            owner.Entries.Enqueue(text.ToString());
        }
    }
}

// Shaped like ASP.NET Core's request-starting log entry (structured values with a QueryString and its template).
class HostingLikeEntry(string query) : IReadOnlyList<KeyValuePair<string, object?>>
{
    private readonly KeyValuePair<string, object?>[] _values =
    [
        new("Protocol", "HTTP/1.1"), new("Method", "GET"), new("Scheme", "http"), new("Host", "127.0.0.1"), new("PathBase", ""),
        new("Path", "/api/auth/external/signin-google"), new("QueryString", query),
        new("{OriginalFormat}", "Request starting {Protocol} {Method} {Scheme}://{Host}{PathBase}{Path}{QueryString}"),
    ];
    public KeyValuePair<string, object?> this[int index] => _values[index];
    public int Count => _values.Length;
    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => ((IEnumerable<KeyValuePair<string, object?>>)_values).GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    public override string ToString() => $"Request starting HTTP/1.1 GET http://127.0.0.1/api/auth/external/signin-google{query}";
}

// A database error like Npgsql's, with a message, an error code and an inner exception.
class SyntheticDbException(string message, string sqlState, Exception inner) : System.Data.Common.DbException(message, inner)
{
    public override string? SqlState => sqlState;
}

// Keeps the formatted log messages, to prove what is (not) logged.
class ListLogger<T> : ILogger<T>
{
    public List<string> Messages { get; } = new();
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Messages) Messages.Add(formatter(state, exception) + (exception is null ? "" : " " + exception.Message));
    }
}

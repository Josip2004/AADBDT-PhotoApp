#:sdk Microsoft.NET.Sdk.Web
#:project ../../backend/PhotoApp.Api/PhotoApp.Api.csproj
#:property NoWarn=NU1903
#:property PublishAot=false

// The browser session cookie (PhotoApp.Session) with the real controllers, Identity and database:
// local login with ?useCookies=true, session restore through /api/auth/me, logout, CSRF protection on the real change
// endpoints (upload, edit, delete, subscription, admin), admin authorization, and session validation (deleted user,
// password change, removed Admin role, lockout) with the real 5-minute interval on a manual clock.
// Against the DISPOSABLE test database only (tests/scripts/run-tests.sh, suite "session-harness", after a fresh
// database with migrations and seed.sql). A local HTTP server on 127.0.0.1, environment Production (so the cookie is
// Secure), cookies handled by hand (no cookie container), external sign-in disabled. Local storage in HARNESS_UPLOADS.
// Google and GitHub in cookie mode are tested in external-login-tests.cs; everything without a database in
// auth-infrastructure-tests.cs. The guard at the bottom is a copy of the one in photo-delete-tests.cs.
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PhotoApp.Api.Activity;
using PhotoApp.Api.Admin;
using PhotoApp.Api.Auth;
using PhotoApp.Api.Controllers;
using PhotoApp.Api.Data;
using PhotoApp.Api.Models;
using PhotoApp.Api.Photos;
using PhotoApp.Api.Subscription;

string cs, uploads, image;
try
{
    (cs, uploads, image) = await HarnessGuard.VerifyAsync();
}
catch (HarnessGuardException error)
{
    Console.WriteLine($"REFUSED: {error.Message}");
    return 2;
}

int pass = 0, fail = 0;
void Check(string name, bool ok, string detail = "") { if (ok) pass++; else fail++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(!ok && detail != "" ? "  -> " + detail : "")}"); }
void Section(string name) => Console.WriteLine($"\n== {name}");

async Task<string> Sql(string query, params (string Name, object Value)[] parameters)
{
    await using var c = new NpgsqlConnection(cs); await c.OpenAsync();
    await using var cmd = new NpgsqlCommand(query, c);
    foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
    return Convert.ToString(await cmd.ExecuteScalarAsync()) ?? "";
}

Check("connected to the disposable database", await Sql("SELECT current_database()") == "photoapp_regression_test");

const string Frontend = "http://localhost:5173";
var tempDir = uploads.TrimEnd(Path.DirectorySeparatorChar) + "-temp";
Directory.CreateDirectory(tempDir);
// One clock for the session cookie, Identity's security stamp check and the bearer tokens, so the 5-minute interval
// and the expiry can be tested without waiting.
var clock = new ManualClock(DateTimeOffset.UtcNow);
var logs = new LogCapture();

var web = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production", ContentRootPath = Path.GetDirectoryName(uploads)! });
web.Configuration.Sources.Clear();
web.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    ["ExternalAuth:Enabled"] = "false",
    ["PhotoStorage:RootPath"] = uploads,
    ["PhotoUpload:TempPath"] = tempDir,
    ["Storage:Provider"] = "Local",
});
web.Logging.ClearProviders();
web.Logging.AddProvider(logs);
web.Logging.SetMinimumLevel(LogLevel.Trace);
web.WebHost.UseUrls("http://127.0.0.1:0");
web.Services.AddSingleton<TimeProvider>(clock);
web.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
web.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(cs));
// The same Identity setup as Program.cs.
web.Services.AddIdentityCore<ApplicationUser>(options =>
    {
        options.Password.RequiredLength = 8;
        options.Password.RequireUppercase = true;
        options.Password.RequireLowercase = true;
        options.Password.RequireDigit = true;
        options.Password.RequireNonAlphanumeric = false;
        options.User.RequireUniqueEmail = true;
    })
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<AppDbContext>()
    .AddSignInManager()
    .AddDefaultTokenProviders();
web.Services.AddPhotoAppAuthentication(web.Configuration, Frontend);
// Identity's security stamp check measures its 5-minute interval with this clock too (test-only; the interval itself
// is the real one from AddPhotoAppAuthentication).
web.Services.PostConfigure<SecurityStampValidatorOptions>(o => o.TimeProvider = clock);
web.Services.AddAuthorization();
web.Services.AddSingleton<ISubscriptionStrategy, FreeStrategy>();
web.Services.AddSingleton<ISubscriptionStrategy, ProStrategy>();
web.Services.AddSingleton<ISubscriptionStrategy, GoldStrategy>();
web.Services.AddScoped<SubscriptionService>();
web.Services.AddScoped<PhotoUploadService>();
web.Services.AddScoped<HashtagService>();
web.Services.AddScoped<PhotoQueryService>();
web.Services.AddScoped<PhotoEditService>();
web.Services.AddScoped<PhotoDeleteService>();
web.Services.AddScoped<PhotoDownloadService>();
web.Services.AddScoped<ExternalLoginService>();
web.Services.AddSingleton<ImageProcessor>();
web.Services.AddPhotoStorage(web.Configuration);
web.Services.AddSingleton<UploadTempFolder>();
web.Services.AddScoped<AdminUserQueryService>();
web.Services.AddScoped<AdminPhotoQueryService>();
web.Services.AddScoped<AdminCommandFactory>();
web.Services.AddScoped<AdminCommandInvoker>();
web.Services.AddScoped<AdminActivityQueryService>();
web.Services.AddScoped<AdminUserStatisticsService>();
web.Services.AddScoped<IActivityObserver, DatabaseActivityObserver>();
web.Services.AddScoped<ActivityPublisher>();
web.Services.AddPhotoAppCors(Frontend);
web.Services.AddControllers().ConfigureApplicationPartManager(manager =>
{
    if (!manager.ApplicationParts.Any(part => part.Name == typeof(PhotosController).Assembly.GetName().Name))
    {
        manager.ApplicationParts.Add(new AssemblyPart(typeof(PhotosController).Assembly));
    }
});

var api = web.Build();
// The same order as Program.cs (HTTPS redirection is left out: plain local test server).
api.UseMiddleware<ActivityMiddleware>();
api.UseExceptionHandler(new ExceptionHandlerOptions
{
    ExceptionHandler = async context =>
    {
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync("An unexpected error occurred. Please try again.");
    }
});
api.UseCors(CorsPolicies.Frontend);
api.UseAuthentication();
api.UseSessionOriginGuard();
api.UseAuthorization();
api.MapControllers();
await api.StartAsync();

await using (var scope = api.Services.CreateAsyncScope())
{
    var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
    foreach (var role in new[] { "User", "Admin" })
    {
        if (!await roles.RoleExistsAsync(role)) await roles.CreateAsync(new IdentityRole(role));
    }
}

using var http = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = new Uri(api.Urls.Single()), Timeout = TimeSpan.FromSeconds(60) };
Check("test server listens only on 127.0.0.1", new Uri(api.Urls.Single()).Host == "127.0.0.1");
var run = Guid.NewGuid().ToString("N")[..6];
const string Password = "Test1234";
var imageBytes = await File.ReadAllBytesAsync(image);
var secrets = new List<string> { Password, "NewPass5678", "WrongPass1" };

// One answer: status, body, the PhotoApp.Session Set-Cookie header and Cache-Control.
async Task<Reply> Send(HttpMethod method, string url, string? cookie = null, string? origin = null, string? bearer = null, HttpContent? content = null)
{
    using var request = new HttpRequestMessage(method, url) { Content = content };
    if (cookie is not null) request.Headers.Add("Cookie", cookie);
    if (origin is not null) request.Headers.TryAddWithoutValidation("Origin", origin);
    if (bearer is not null) request.Headers.Authorization = new("Bearer", bearer);
    using var response = await http.SendAsync(request);
    var setCookie = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.FirstOrDefault(v => v.StartsWith("PhotoApp.Session=")) ?? "" : "";
    var reply = new Reply((int)response.StatusCode, await response.Content.ReadAsStringAsync(), setCookie, response.Headers.CacheControl?.ToString() ?? "");
    if (reply.Session != "") secrets.Add(reply.Session.Split('=', 2)[1]);
    return reply;
}

async Task<string> Register(string name, string package = "GOLD", bool admin = false)
{
    var email = $"{name}-{run}@test.local";
    var registered = await Send(HttpMethod.Post, "/api/auth/register", content: JsonContent.Create(new { email, password = Password, package }));
    if (registered.Status != 201) throw new InvalidOperationException($"registration of {name} failed: {registered.Status}");
    if (admin)
    {
        await Sql("""
            INSERT INTO "AspNetUserRoles" ("UserId", "RoleId")
            SELECT u."Id", r."Id" FROM "AspNetUsers" u, "AspNetRoles" r WHERE u."NormalizedEmail" = upper(@e) AND r."Name" = 'Admin'
            """, ("e", email));
    }
    return email;
}

Task<Reply> CookieLogin(string email, string password = Password, string? origin = Frontend) =>
    Send(HttpMethod.Post, "/api/auth/login?useCookies=true", origin: origin, content: JsonContent.Create(new { email, password }));

async Task<string> Session(string email) => (await CookieLogin(email)).Session.Split(';')[0];

async Task<string> BearerToken(string email)
{
    var login = await Send(HttpMethod.Post, "/api/auth/login", content: JsonContent.Create(new { email, password = Password }));
    using var json = JsonDocument.Parse(login.Body);
    var token = json.RootElement.GetProperty("accessToken").GetString()!;
    secrets.Add(token);
    return token;
}

Task<string> UserId(string email) => Sql("""SELECT "Id" FROM "AspNetUsers" WHERE "NormalizedEmail" = upper(@e)""", ("e", email));

async Task<(string Email, string[] Roles)> Me(string? cookie = null, string? bearer = null)
{
    var me = await Send(HttpMethod.Get, "/api/auth/me", cookie, bearer: bearer);
    if (me.Status != 200) return ("", []);
    using var json = JsonDocument.Parse(me.Body);
    return (json.RootElement.GetProperty("email").GetString()!, json.RootElement.GetProperty("roles").EnumerateArray().Select(r => r.GetString()!).Order().ToArray());
}

MultipartFormDataContent UploadForm(string description)
{
    var form = new MultipartFormDataContent();
    var file = new ByteArrayContent(imageBytes);
    file.Headers.ContentType = new("image/png");
    form.Add(file, "File", "patches.png");
    form.Add(new StringContent(description), "Description");
    return form;
}

int StoredFiles() => Directory.Exists(uploads) ? Directory.GetFiles(uploads).Length : 0;
Task<string> PhotoCount(string ownerId) => Sql("""SELECT count(*) FROM "Photos" WHERE "OwnerId" = @o""", ("o", ownerId));

async Task<string> Activity(string action, string since)
{
    for (var i = 0; i < 50; i++)
    {
        var row = await Sql("""
            SELECT "StatusCode" || '|' || "IsSuccessful" || '|' || "ActorRole" || '|' || coalesce("UserId", '') || '|' || coalesce("Details", '')
            FROM "ActivityLogs" WHERE "Action" = @a AND "Id" > @since::int ORDER BY "Id" DESC LIMIT 1
            """, ("a", action), ("since", since));
        if (row != "") return row;
        await Task.Delay(100);
    }
    return "";
}
Task<string> LastActivityId() => Sql("""SELECT coalesce(max("Id"), 0) FROM "ActivityLogs" """);

bool CookieAttributesOk(string setCookie)
{
    var parts = setCookie.Split(';').Select(p => p.Trim().ToLowerInvariant()).ToArray();
    return setCookie.StartsWith("PhotoApp.Session=CfDJ8") && parts.Contains("path=/") && parts.Contains("httponly") && parts.Contains("samesite=strict")
        && parts.Contains("secure") && !parts.Any(p => p.StartsWith("expires=") || p.StartsWith("domain=") || p.StartsWith("max-age="));
}
bool Deletes(string setCookie) => setCookie.StartsWith("PhotoApp.Session=;") && setCookie.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase);

var user = await Register("user");
var admin = await Register("admin", admin: true);
var userId = await UserId(user);

// ---------------------------------------------------------------------------------------------------------
Section("1. Bearer login is unchanged");
var bearerLogin = await Send(HttpMethod.Post, "/api/auth/login", content: JsonContent.Create(new { email = user, password = Password }));
using (var json = JsonDocument.Parse(bearerLogin.Body))
{
    Check("login without useCookies: 200 with accessToken, refreshToken and expiresIn",
        bearerLogin.Status == 200 && json.RootElement.TryGetProperty("accessToken", out _) && json.RootElement.TryGetProperty("refreshToken", out _) && json.RootElement.TryGetProperty("expiresIn", out _), $"{bearerLogin.Status}");
}
Check("... and no session cookie", bearerLogin.Session == "");
var userBearer = await BearerToken(user);
Check("/api/auth/me with the bearer token: the user", (await Me(bearer: userBearer)).Email == user);

// ---------------------------------------------------------------------------------------------------------
Section("2. Login with the browser session cookie");
var since = await LastActivityId();
var cookieLogin = await CookieLogin(user);
Check("login?useCookies=true from the frontend: 204 with an empty body", cookieLogin.Status == 204 && cookieLogin.Body == "", $"{cookieLogin.Status} {cookieLogin.Body}");
Check("... no access or refresh token in the answer", !cookieLogin.Body.Contains("accessToken") && !cookieLogin.Body.Contains("refreshToken"));
Check("... session cookie: HttpOnly, SameSite=Strict, path=/, Secure, host-only, no expiry date", CookieAttributesOk(cookieLogin.Session), cookieLogin.Session);
Check("... not cacheable", cookieLogin.CacheControl.Contains("no-store"), cookieLogin.CacheControl);
Check("activity: auth.login 204 by the user, 'Browser session'", await Activity(ActivityActions.AuthLogin, since) == $"204|true|User|{userId}|Browser session");
var userSession = cookieLogin.Session.Split(';')[0];
var wrongPassword = await CookieLogin(user, "WrongPass1");
Check("wrong password in cookie mode: 401 and no session cookie", wrongPassword.Status == 401 && wrongPassword.Session == "", $"{wrongPassword.Status}");
var unknown = await CookieLogin($"nobody-{run}@test.local");
Check("unknown user in cookie mode: 401 and no session cookie", unknown.Status == 401 && unknown.Session == "");
foreach (var origin in new[] { (string?)null, "http://evil.example", "null", Frontend + "/" })
{
    var refused = await CookieLogin(user, origin: origin);
    Check($"login CSRF: cookie-mode login with Origin '{origin ?? "(none)"}' is refused (403), no session cookie",
        refused.Status == 403 && refused.Body == SessionOriginGuard.RefusedMessage && refused.Session == "", $"{refused.Status} {refused.Body}");
}

// ---------------------------------------------------------------------------------------------------------
Section("3. The session survives a page refresh (a new client with only the cookie)");
using (var refreshed = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = http.BaseAddress })
{
    using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
    request.Headers.Add("Cookie", userSession);
    using var response = await refreshed.SendAsync(request);
    var body = await response.Content.ReadAsStringAsync();
    Check("/api/auth/me with only the session cookie: 200 with the user's email and roles", (int)response.StatusCode == 200 && body.Contains(user) && body.Contains("\"User\""), $"{(int)response.StatusCode}");
}
Check("an invalid bearer token with a valid session cookie: 401 (no fallback to the cookie)", (await Send(HttpMethod.Get, "/api/auth/me", userSession, bearer: "not-a-real-token")).Status == 401);
Check("no cookie and no token: 401", (await Send(HttpMethod.Get, "/api/auth/me")).Status == 401);
var tampered = userSession[..^4] + (userSession.EndsWith("AAAA") ? "BBBB" : "AAAA");
Check("a changed session cookie: 401", (await Send(HttpMethod.Get, "/api/auth/me", tampered)).Status == 401);

// ---------------------------------------------------------------------------------------------------------
Section("4. CSRF: change requests with the session cookie need the frontend Origin");
var filesBefore = StoredFiles();
var photosBefore = await PhotoCount(userId);
var csrfUpload = await Send(HttpMethod.Post, "/api/photos/upload", userSession, content: UploadForm("CSRF upload"));
Check("multipart upload with the session cookie and no Origin: 403", csrfUpload.Status == 403 && csrfUpload.Body == SessionOriginGuard.RefusedMessage, $"{csrfUpload.Status} {csrfUpload.Body}");
var evilUpload = await Send(HttpMethod.Post, "/api/photos/upload", userSession, "http://evil.example", content: UploadForm("CSRF upload"));
Check("multipart upload with the session cookie from another site: 403", evilUpload.Status == 403);
Check("... no photo row and no file was created", await PhotoCount(userId) == photosBefore && StoredFiles() == filesBefore);
var upload = await Send(HttpMethod.Post, "/api/photos/upload", userSession, Frontend, content: UploadForm("Uploaded with the session cookie"));
Check("upload with the session cookie and the frontend Origin: 201", upload.Status == 201, $"{upload.Status} {upload.Body}");
var photoId = upload.Status == 201 ? JsonDocument.Parse(upload.Body).RootElement.GetProperty("id").GetInt32() : 0;
var csrfEdit = await Send(HttpMethod.Put, $"/api/photos/{photoId}", userSession, content: JsonContent.Create(new { description = "Changed by CSRF", hashtags = Array.Empty<string>() }));
Check("edit with the session cookie and no Origin: 403, description unchanged", csrfEdit.Status == 403
    && await Sql("""SELECT "Description" FROM "Photos" WHERE "Id" = @id""", ("id", photoId)) == "Uploaded with the session cookie", $"{csrfEdit.Status}");
var csrfDelete = await Send(HttpMethod.Delete, $"/api/photos/{photoId}", userSession, "http://evil.example");
Check("delete with the session cookie from another site: 403, the photo and its file stay", csrfDelete.Status == 403
    && await Sql("""SELECT count(*) FROM "Photos" WHERE "Id" = @id""", ("id", photoId)) == "1" && StoredFiles() > filesBefore, $"{csrfDelete.Status}");
var csrfChange = await Send(HttpMethod.Post, "/api/subscription/change", userSession, content: JsonContent.Create(new { package = "PRO" }));
Check("subscription change with the session cookie and no Origin: 403, no pending package", csrfChange.Status == 403
    && await Sql("""SELECT coalesce("PendingPackage", '') FROM "AspNetUsers" WHERE "Id" = @id""", ("id", userId)) == "", $"{csrfChange.Status}");
var adminSession = await Session(admin);
var csrfAdmin = await Send(HttpMethod.Delete, $"/api/admin/photos/{photoId}", adminSession);
Check("admin delete with the admin session cookie and no Origin: 403, the photo stays", csrfAdmin.Status == 403
    && await Sql("""SELECT count(*) FROM "Photos" WHERE "Id" = @id""", ("id", photoId)) == "1", $"{csrfAdmin.Status}");
var bearerNoOrigin = await Send(HttpMethod.Put, $"/api/photos/{photoId}", userSession, bearer: userBearer, content: JsonContent.Create(new { description = "Edited with the bearer token", hashtags = Array.Empty<string>() }));
Check("a valid bearer token (with the cookie, no Origin) is not refused: the API client path is unchanged", bearerNoOrigin.Status is >= 200 and < 300, $"{bearerNoOrigin.Status} {bearerNoOrigin.Body}");
var edit = await Send(HttpMethod.Put, $"/api/photos/{photoId}", userSession, Frontend, content: JsonContent.Create(new { description = "Edited with the session cookie", hashtags = Array.Empty<string>() }));
Check("edit with the session cookie and the frontend Origin: allowed", edit.Status is >= 200 and < 300
    && await Sql("""SELECT "Description" FROM "Photos" WHERE "Id" = @id""", ("id", photoId)) == "Edited with the session cookie", $"{edit.Status}");
var delete = await Send(HttpMethod.Delete, $"/api/photos/{photoId}", userSession, Frontend);
Check("delete with the session cookie and the frontend Origin: 204", delete.Status == 204 && await Sql("""SELECT count(*) FROM "Photos" WHERE "Id" = @id""", ("id", photoId)) == "0");

// ---------------------------------------------------------------------------------------------------------
Section("5. Admin authorization with the session cookie");
var userAdmin = await Send(HttpMethod.Get, "/api/admin/users", userSession);
Check("user session on an admin endpoint: 403", userAdmin.Status == 403, $"{userAdmin.Status}");
Check("admin session on an admin endpoint: 200", (await Send(HttpMethod.Get, "/api/admin/users", adminSession)).Status == 200);
Check("anonymous on an admin endpoint: 401", (await Send(HttpMethod.Get, "/api/admin/users")).Status == 401);
Check("a user bearer token with an admin session cookie: 403 (the token decides)", (await Send(HttpMethod.Get, "/api/admin/users", adminSession, bearer: userBearer)).Status == 403);

// ---------------------------------------------------------------------------------------------------------
Section("6. Session validation every 5 minutes (deleted user, password change, removed Admin role, lockout)");
var passwordUser = await Register("password");
var roleUser = await Register("role", admin: true);
var deletedUser = await Register("deleted");
var lockedUser = await Register("locked");
var bystander = await Register("bystander");
var passwordSession = await Session(passwordUser);
var passwordBearer = await BearerToken(passwordUser);
var roleSession = await Session(roleUser);
var deletedSession = await Session(deletedUser);
var lockedSession = await Session(lockedUser);
var bystanderSession = await Session(bystander);
Check("the configured validation interval is 5 minutes", api.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<SecurityStampValidatorOptions>>().Value.ValidationInterval == TimeSpan.FromMinutes(5));
var stampBefore = await Sql("""SELECT "SecurityStamp" FROM "AspNetUsers" WHERE "NormalizedEmail" = upper(@e)""", ("e", lockedUser));
await using (var scope = api.Services.CreateAsyncScope())
{
    var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    var changed = await users.ChangePasswordAsync((await users.FindByEmailAsync(passwordUser))!, Password, "NewPass5678");
    var removed = await users.RemoveFromRoleAsync((await users.FindByEmailAsync(roleUser))!, "Admin");
    var deleted = await users.DeleteAsync((await users.FindByEmailAsync(deletedUser))!);
    var locked = await users.SetLockoutEndDateAsync((await users.FindByEmailAsync(lockedUser))!, DateTimeOffset.UtcNow.AddHours(1));
    Check("setup: password changed, Admin role removed, user deleted, account locked", changed.Succeeded && removed.Succeeded && deleted.Succeeded && locked.Succeeded);
}
var stampAfter = await Sql("""SELECT "SecurityStamp" FROM "AspNetUsers" WHERE "NormalizedEmail" = upper(@e)""", ("e", lockedUser));
Check("a lockout does NOT change the security stamp (so Identity's stamp check alone would not end the session)", stampBefore == stampAfter && stampBefore != "");
Check("documented: within the 5-minute interval the old session still works (password changed: 200)", (await Send(HttpMethod.Get, "/api/auth/me", passwordSession)).Status == 200);
Check("documented: within the interval the removed Admin role still works", (await Send(HttpMethod.Get, "/api/admin/users", roleSession)).Status == 200);
clock.Advance(TimeSpan.FromMinutes(6));
var afterPassword = await Send(HttpMethod.Get, "/api/auth/me", passwordSession);
Check("after the interval: password changed -> 401, and the cookie is deleted", afterPassword.Status == 401 && Deletes(afterPassword.Session), $"{afterPassword.Status} {afterPassword.Session}");
var afterRoleAdmin = await Send(HttpMethod.Get, "/api/admin/users", roleSession);
Check("after the interval: removed Admin role -> admin endpoint 403", afterRoleAdmin.Status == 403, $"{afterRoleAdmin.Status}");
var refreshedRole = afterRoleAdmin.Session != "" ? afterRoleAdmin.Session.Split(';')[0] : roleSession;
var roleMe = await Me(refreshedRole);
Check("... the session itself continues, rebuilt from the database: roles are now User only", roleMe.Email == roleUser && roleMe.Roles.SequenceEqual(["User"]), string.Join(",", roleMe.Roles));
var afterDelete = await Send(HttpMethod.Get, "/api/auth/me", deletedSession);
Check("after the interval: deleted user -> 401", afterDelete.Status == 401, $"{afterDelete.Status}");
var afterLock = await Send(HttpMethod.Get, "/api/auth/me", lockedSession);
Check("after the interval: locked account -> 401 (SessionStampValidator's extra check), the cookie is deleted", afterLock.Status == 401 && Deletes(afterLock.Session), $"{afterLock.Status}");
Check("a locked account cannot log in with a new cookie either", (await CookieLogin(lockedUser)).Session == "");
Check("an unrelated user's session is not affected", (await Me(bystanderSession)).Email == bystander);
Check("documented limitation: the bearer token of the user whose password changed still works until it expires",
    (await Me(bearer: passwordBearer)).Email == passwordUser);
Check("the new password works with a new session cookie", (await CookieLogin(passwordUser, "NewPass5678")).Status == 204);

// ---------------------------------------------------------------------------------------------------------
Section("7. Logout");
var logoutUser = await Register("logout");
var logoutUserId = await UserId(logoutUser);
var logoutSession = await Session(logoutUser);
var otherBrowser = await Session(logoutUser);
var refusedLogout = await Send(HttpMethod.Post, "/api/auth/logout", logoutSession);
Check("logout without Origin: 403, the cookie is not touched", refusedLogout.Status == 403 && refusedLogout.Session == "", $"{refusedLogout.Status}");
Check("logout from another site: 403", (await Send(HttpMethod.Post, "/api/auth/logout", logoutSession, "http://evil.example")).Status == 403);
Check("... the session still works after the refused logouts", (await Me(logoutSession)).Email == logoutUser);
var stampBeforeLogout = await Sql("""SELECT "SecurityStamp" FROM "AspNetUsers" WHERE "Id" = @id""", ("id", logoutUserId));
since = await LastActivityId();
var logout = await Send(HttpMethod.Post, "/api/auth/logout", logoutSession, Frontend);
Check("logout from the frontend: 204, the cookie is deleted in the browser, not cacheable",
    logout.Status == 204 && Deletes(logout.Session) && logout.CacheControl.Contains("no-store"), $"{logout.Status} {logout.Session}");
Check("activity: auth.logout 204 by the user", await Activity(ActivityActions.AuthLogout, since) == $"204|true|User|{logoutUserId}|");
Check("the browser without the cookie is logged out: /api/auth/me 401", (await Send(HttpMethod.Get, "/api/auth/me")).Status == 401);
Check("another browser of the same user stays signed in (logout ends only this browser's session)", (await Me(otherBrowser)).Email == logoutUser);
Check("the user's bearer tokens are not affected", (await Me(bearer: await BearerToken(logoutUser))).Email == logoutUser);
Check("the security stamp was not changed by logout (no global sign-out)",
    await Sql("""SELECT "SecurityStamp" FROM "AspNetUsers" WHERE "Id" = @id""", ("id", logoutUserId)) == stampBeforeLogout);
// A stateless cookie cannot be revoked by deleting it in one browser. This is a documented limitation, not a bug.
Check("documented limitation: a copy of the cookie made before logout still works until it expires or the password changes",
    (await Me(logoutSession)).Email == logoutUser);
var anonymousLogout = await Send(HttpMethod.Post, "/api/auth/logout", origin: Frontend);
Check("logout without a session: 204", anonymousLogout.Status == 204);

// ---------------------------------------------------------------------------------------------------------
Section("8. Sliding expiry with the real Identity setup");
var slidingSession = await Session(bystander);
clock.Advance(TimeSpan.FromHours(5));
var slid = await Send(HttpMethod.Get, "/api/auth/me", slidingSession);
Check("after 5 hours of the 8: still valid and renewed (new cookie)", slid.Status == 200 && slid.Session.StartsWith("PhotoApp.Session=CfDJ8"), $"{slid.Status}");
clock.Advance(TimeSpan.FromHours(4));
Check("9 hours after login: the original cookie has expired (401)", (await Send(HttpMethod.Get, "/api/auth/me", slidingSession)).Status == 401);
Check("... the renewed cookie is still valid", slid.Session != "" && (await Send(HttpMethod.Get, "/api/auth/me", slid.Session.Split(';')[0])).Status == 200);

// ---------------------------------------------------------------------------------------------------------
Section("9. No passwords, cookies or tokens in the application log");
await Task.Delay(300);
var entries = logs.Entries.ToList();
Check("the host logged something (the capture works)", entries.Count > 20, entries.Count.ToString());
var leaked = secrets.Where(s => s.Length >= 8 && entries.Any(e => e.Contains(s))).ToList();
Check("no log entry at any level contains a password, session cookie or bearer token", leaked.Count == 0, $"{leaked.Count} values");
var leakedInActivity = await Sql("""SELECT count(*) FROM "ActivityLogs" WHERE "Details" ILIKE '%CfDJ8%' OR "Details" ILIKE '%Test1234%' OR "Details" ILIKE '%NewPass%' OR "Details" ILIKE '%Bearer %'""");
Check("no activity row contains a password, cookie or token", leakedInActivity == "0", leakedInActivity);

await api.StopAsync();
Console.WriteLine($"\nRESULT session-harness: {pass} passed, {fail} failed");
return fail == 0 ? 0 : 1;

record Reply(int Status, string Body, string Session, string CacheControl);

class ManualClock(DateTimeOffset now) : TimeProvider
{
    private DateTimeOffset _now = now;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

// Everything a log provider receives at every level: message, structured values and exception.
class LogCapture : ILoggerProvider
{
    public System.Collections.Concurrent.ConcurrentQueue<string> Entries { get; } = new();
    public ILogger CreateLogger(string category) => new Logger(this, category);
    public void Dispose() { }

    private sealed class Logger(LogCapture owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = new System.Text.StringBuilder($"{logLevel} {category}: {formatter(state, exception)}");
            if (state is IEnumerable<KeyValuePair<string, object?>> values) foreach (var (k, v) in values) text.Append($" | {k}={v}");
            if (exception is not null) text.Append(" | exception: ").Append(exception);
            owner.Entries.Enqueue(text.ToString());
        }
    }
}

class HarnessGuardException(string message) : Exception(message);

// The same rules as tests/e2e/lib/safety.mjs: only the recorded disposable cluster and tests/output.
static class HarnessGuard
{
    static string Need(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : throw new HarnessGuardException($"{name} is missing");

    static void Require(bool ok, string reason) { if (!ok) throw new HarnessGuardException(reason); }

    // The full path, only if it is inside the output folder and no part of it is a link or junction.
    static string Inside(string outputDir, string target)
    {
        var full = Path.GetFullPath(target);
        var rel = Path.GetRelativePath(outputDir, full);
        Require(rel != "." && !rel.StartsWith("..") && !Path.IsPathRooted(rel), $"path is outside {outputDir}: {target}");
        var current = outputDir;
        foreach (var part in rel.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            if (!Path.Exists(current)) break;
            Require(!File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint), $"path contains a symbolic link or junction: {current}");
        }
        return full;
    }

    public static async Task<(string Cs, string Uploads, string Image)> VerifyAsync()
    {
        var cs = Need("HARNESS_CS");
        var expectedSysid = Need("TEST_EXPECTED_SYSID");
        var realSysid = Need("PHOTOAPP_REAL_SYSID");
        var outputDir = Path.GetFullPath(Need("TEST_OUTPUT_DIR")).TrimEnd(Path.DirectorySeparatorChar);
        Require(Path.GetFileName(outputDir) == "output" && Path.GetFileName(Path.GetDirectoryName(outputDir)) == "tests", "TEST_OUTPUT_DIR must be the tests/output folder");
        Require(Directory.Exists(outputDir) && !File.GetAttributes(outputDir).HasFlag(FileAttributes.ReparsePoint), "TEST_OUTPUT_DIR must be a real folder");

        NpgsqlConnectionStringBuilder csb;
        try { csb = new NpgsqlConnectionStringBuilder(cs); } catch (Exception) { throw new HarnessGuardException("HARNESS_CS is not a valid connection string"); }
        Require(csb.Host == "127.0.0.1", $"host must be exactly 127.0.0.1, got {csb.Host}");
        Require(csb.Port == 5435, $"port must be exactly 5435, got {csb.Port}");
        Require(csb.Database == "photoapp_regression_test", $"database must be exactly photoapp_regression_test, got {csb.Database}");
        Require(csb.Username == "photoapp_test", "only the dedicated synthetic test login is allowed");
        Require(Regex.IsMatch(expectedSysid, @"^\d{10,20}$") && Regex.IsMatch(realSysid, @"^\d{10,20}$"), "system identifiers are missing or invalid");
        Require(expectedSysid != realSysid, "the expected system identifier is the real cluster");

        var uploads = Inside(outputDir, Need("HARNESS_UPLOADS"));
        Require(Directory.Exists(uploads), "HARNESS_UPLOADS does not exist");
        // The upload temp folder is created next to it, so it must be inside the output folder too.
        Inside(outputDir, uploads.TrimEnd(Path.DirectorySeparatorChar) + "-temp");
        var image = Path.GetFullPath(Need("HARNESS_IMAGE"));
        Require(File.Exists(image), "HARNESS_IMAGE does not exist");

        // Live identity: the database and cluster really are the recorded disposable ones (read-only query).
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT current_database() || '|' || (SELECT system_identifier FROM pg_control_system())", connection);
        var identity = Convert.ToString(await command.ExecuteScalarAsync());
        Require(identity == $"photoapp_regression_test|{expectedSysid}", $"database identity mismatch: {identity}");
        return (cs, uploads, image);
    }
}

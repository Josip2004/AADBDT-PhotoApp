#:sdk Microsoft.NET.Sdk.Web
#:project ../../backend/PhotoApp.Api/PhotoApp.Api.csproj
#:property NoWarn=NU1903
#:property PublishAot=false

// Step 10B: local registration is atomic (AuthController.Register: the account and its User role in one transaction).
// Against the DISPOSABLE test database only (started by tests/scripts/run-tests.sh, suite "registration-harness",
// after a fresh database with migrations and seed.sql). A local HTTP server on 127.0.0.1 runs the real AuthController,
// the real ActivityMiddleware and the real DatabaseActivityObserver. External sign-in is disabled.
// Failures are injected by a TEST-ONLY UserManager subclass (FaultInjectingUserManager below), registered with
// Identity's own AddUserManager. Production code is unchanged, and no role is renamed in the database.
// The guard at the bottom is a copy of the one in activation-tests.cs.
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using PhotoApp.Api.Activity;
using PhotoApp.Api.Auth;
using PhotoApp.Api.Controllers;
using PhotoApp.Api.Data;
using PhotoApp.Api.Models;
using PhotoApp.Api.Subscription;

string cs;
try
{
    (cs, _, _) = await HarnessGuard.VerifyAsync();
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

var web = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production", ContentRootPath = AppContext.BaseDirectory });
web.Configuration.Sources.Clear();
web.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    // External sign-in is off, as in every test API.
    ["ExternalAuth:Enabled"] = "false",
    ["Logging:LogLevel:Default"] = "Warning",
});
web.Logging.ClearProviders();
web.WebHost.UseUrls("http://127.0.0.1:0");
web.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
web.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(cs));
// The same Identity setup as Program.cs, plus the test-only UserManager.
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
    .AddUserManager<FaultInjectingUserManager>()
    .AddSignInManager()
    .AddDefaultTokenProviders();
web.Services.AddPhotoAppAuthentication(web.Configuration, "http://localhost:5173");
web.Services.AddAuthorization();
web.Services.AddSingleton<ISubscriptionStrategy, FreeStrategy>();
web.Services.AddSingleton<ISubscriptionStrategy, ProStrategy>();
web.Services.AddSingleton<ISubscriptionStrategy, GoldStrategy>();
web.Services.AddScoped<SubscriptionService>();
web.Services.AddScoped<IActivityObserver, DatabaseActivityObserver>();
web.Services.AddScoped<ActivityPublisher>();
web.Services.AddControllers().ConfigureApplicationPartManager(manager =>
{
    if (!manager.ApplicationParts.Any(part => part.Name == typeof(AuthController).Assembly.GetName().Name))
    {
        manager.ApplicationParts.Add(new AssemblyPart(typeof(AuthController).Assembly));
    }
});

var api = web.Build();
// The same order as Program.cs (HTTPS redirection and CORS are left out: plain local test server, no browser).
api.UseMiddleware<ActivityMiddleware>();
api.UseExceptionHandler(new ExceptionHandlerOptions
{
    ExceptionHandler = async context =>
    {
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync("An unexpected error occurred. Please try again.");
    }
});
api.UseAuthentication();
api.UseSessionOriginGuard();
api.UseAuthorization();
api.MapControllers();
await api.StartAsync();

// The roles the API creates at startup.
await using (var scope = api.Services.CreateAsyncScope())
{
    var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
    foreach (var role in new[] { "User", "Admin" })
    {
        if (!await roles.RoleExistsAsync(role)) await roles.CreateAsync(new IdentityRole(role));
    }
}

using var http = new HttpClient { BaseAddress = new Uri(api.Urls.Single()), Timeout = TimeSpan.FromSeconds(60) };
var run = Guid.NewGuid().ToString("N")[..6];
string NewEmail(string name) => $"{name}-{run}@test.local";
const string Password = "Test1234";
const string GeneralError = "An unexpected error occurred. Please try again.";
const string RoleError = "The account could not be created. Please try again.";

async Task<(int Status, string Body)> Register(string email, string? package, string password = Password)
{
    using var response = await http.PostAsJsonAsync("/api/auth/register", new { email, password, package });
    return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
}

async Task<string?> Login(string email)
{
    using var response = await http.PostAsJsonAsync("/api/auth/login", new { email, password = Password });
    if (response.StatusCode != HttpStatusCode.OK) return null;
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    return json.RootElement.TryGetProperty("accessToken", out var token) ? token.GetString() : null;
}

Task<string> UserCount(string email) => Sql("""SELECT count(*) FROM "AspNetUsers" WHERE "NormalizedEmail" = upper(@e)""", ("e", email));
Task<string> Orphans() => Sql("""SELECT count(*) FROM "AspNetUserRoles" ur WHERE NOT EXISTS (SELECT 1 FROM "AspNetUsers" u WHERE u."Id" = ur."UserId")""");
Task<string> UsersWithoutRole() => Sql("""SELECT count(*) FROM "AspNetUsers" u WHERE NOT EXISTS (SELECT 1 FROM "AspNetUserRoles" ur WHERE ur."UserId" = u."Id")""");
Task<string> RoleOf(string email) => Sql("""
    SELECT coalesce(string_agg(r."Name", ',' ORDER BY r."Name"), '') FROM "AspNetUsers" u
    JOIN "AspNetUserRoles" ur ON ur."UserId" = u."Id" JOIN "AspNetRoles" r ON r."Id" = ur."RoleId"
    WHERE u."NormalizedEmail" = upper(@e)
    """, ("e", email));

// The activity of the newest registration since a moment, polled because it is written after the response.
async Task<string> RegisterActivitySince(DateTime since)
{
    for (var i = 0; i < 50; i++)
    {
        var row = await Sql("""
            -- PostgreSQL writes a boolean as true/false.
            SELECT "StatusCode" || '|' || "IsSuccessful" || '|' || coalesce("Details", '') || '|' || coalesce("TargetId", '') || '|' || coalesce("UserId", '')
            FROM "ActivityLogs" WHERE "Action" = 'auth.register' AND "TimestampUtc" >= @since ORDER BY "Id" DESC LIMIT 1
            """, ("since", since));
        if (row != "") return row;
        await Task.Delay(100);
    }
    return "";
}

var usersWithoutRoleBefore = await UsersWithoutRole();
var orphansBefore = await Orphans();
Check("before: no orphaned user-role rows", orphansBefore == "0", orphansBefore);

// ---------------------------------------------------------------------------------------------------------
Section("1. Successful registration");
var proEmail = NewEmail("pro");
var start = DateTime.UtcNow.AddSeconds(-1);
var ok = await Register(proEmail, "PRO");
Check("PRO registration: HTTP 201", ok.Status == 201, $"{ok.Status} {ok.Body}");
Check("account exists exactly once", await UserCount(proEmail) == "1");
Check("the User role is assigned", await RoleOf(proEmail) == "User", await RoleOf(proEmail));
Check("package PRO is saved", await Sql("""SELECT "CurrentPackage" FROM "AspNetUsers" WHERE "NormalizedEmail" = upper(@e)""", ("e", proEmail)) == "PRO");
var token = await Login(proEmail);
Check("login afterwards returns a token", !string.IsNullOrEmpty(token));
using (var me = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me"))
{
    me.Headers.Authorization = new("Bearer", token);
    using var meResponse = await http.SendAsync(me);
    var meBody = await meResponse.Content.ReadAsStringAsync();
    Check("/api/auth/me: 200 with the role User", meResponse.StatusCode == HttpStatusCode.OK && meBody.Contains("\"roles\":[\"User\"]"), $"{(int)meResponse.StatusCode} {meBody}");
}
var okActivity = await RegisterActivitySince(start);
Check("activity: 201, successful, 'Package PRO', target is the new user", okActivity.StartsWith("201|true|Package PRO|") && okActivity.Split('|')[3].Length > 0, okActivity);

var freeEmail = NewEmail("default");
var free = await Register(freeEmail, null);
Check("registration without a package: 201 and FREE (unchanged default)", free.Status == 201
    && await Sql("""SELECT "CurrentPackage" FROM "AspNetUsers" WHERE "NormalizedEmail" = upper(@e)""", ("e", freeEmail)) == "FREE");

// ---------------------------------------------------------------------------------------------------------
Section("2. Existing rejections are unchanged and save nothing");
var duplicate = await Register(proEmail, "GOLD");
Check("same email again: 400, still one account, package still PRO", duplicate.Status == 400 && await UserCount(proEmail) == "1"
    && await Sql("""SELECT "CurrentPackage" FROM "AspNetUsers" WHERE "NormalizedEmail" = upper(@e)""", ("e", proEmail)) == "PRO", $"{duplicate.Status}");
var weakEmail = NewEmail("weak");
var weak = await Register(weakEmail, "FREE", "short");
Check("weak password: 400 with Identity's messages, no account", weak.Status == 400 && weak.Body.Contains("Passwords must be at least 8 characters") && await UserCount(weakEmail) == "0", $"{weak.Status} {weak.Body}");
var unknown = await Register(NewEmail("unknown"), "PLATINUM");
Check("unknown package: 400 'Unknown package.'", unknown.Status == 400 && unknown.Body.Contains("Unknown package."));

// ---------------------------------------------------------------------------------------------------------
foreach (var (mode, title, expectedBody) in new[]
{
    ("throw", "AddToRoleAsync throws an exception", GeneralError),
    ("fail", "AddToRoleAsync returns a failed IdentityResult (nothing written)", RoleError),
    ("fail-after-save", "the role row is written, then AddToRoleAsync reports failure", RoleError),
})
{
    Section($"3. Role assignment failure: {title}");
    var email = NewEmail(mode);
    FaultInjectingUserManager.Faults[email.ToUpperInvariant()] = mode;
    var since = DateTime.UtcNow.AddSeconds(-1);
    var result = await Register(email, "GOLD");
    FaultInjectingUserManager.Faults.TryRemove(email.ToUpperInvariant(), out _);

    Check($"{mode}: HTTP 500", result.Status == 500, $"{result.Status} {result.Body}");
    Check($"{mode}: safe message only ('{expectedBody}')", result.Body == expectedBody, result.Body);
    Check($"{mode}: no technical details in the answer", !Regex.IsMatch(result.Body, "harness|Exception|Npgsql|SELECT|stack", RegexOptions.IgnoreCase));
    Check($"{mode}: the fault was really injected", FaultInjectingUserManager.Injected.Contains(email.ToUpperInvariant()));
    Check($"{mode}: no account was saved", await UserCount(email) == "0", await UserCount(email));
    Check($"{mode}: no orphaned user-role rows", await Orphans() == "0", await Orphans());
    Check($"{mode}: login with that email fails (401)", await Login(email) is null);
    var activity = await RegisterActivitySince(since);
    var parts = activity.Split('|');
    Check($"{mode}: failed activity recorded (500, not successful, anonymous, no target)",
        parts.Length == 5 && parts[0] == "500" && parts[1] == "false" && parts[3] == "" && parts[4] == "", activity);
    if (mode != "throw")
    {
        Check($"{mode}: activity details say the role could not be assigned and nothing was saved",
            parts.Length == 5 && parts[2] == "Failed: the User role could not be assigned; nothing was saved", activity);
    }

    var again = await Register(email, "GOLD");
    Check($"{mode}: the same email can register normally afterwards (201, role User, GOLD)", again.Status == 201
        && await RoleOf(email) == "User"
        && await Sql("""SELECT "CurrentPackage" FROM "AspNetUsers" WHERE "NormalizedEmail" = upper(@e)""", ("e", email)) == "GOLD", $"{again.Status}");
}

// ---------------------------------------------------------------------------------------------------------
Section("4. After the failures");
var afterEmail = NewEmail("after");
var after = await Register(afterEmail, "FREE");
Check("a new normal registration still succeeds (201, role User)", after.Status == 201 && await RoleOf(afterEmail) == "User");
Check("still no orphaned user-role rows", await Orphans() == "0");
Check("no new account without a role (same count as before this harness)", await UsersWithoutRole() == usersWithoutRoleBefore, $"{usersWithoutRoleBefore} -> {await UsersWithoutRole()}");
Check("the User role still exists unchanged", await Sql("""SELECT count(*) FROM "AspNetRoles" WHERE "Name" = 'User' AND "NormalizedName" = 'USER'""") == "1");

await api.StopAsync();
Console.WriteLine($"\nRESULT registration-harness: {pass} passed, {fail} failed");
return fail == 0 ? 0 : 1;

// TEST-ONLY: the real UserManager, except that AddToRoleAsync can be made to fail for chosen emails.
//   throw            -> throws before anything is written
//   fail             -> returns a failed IdentityResult before anything is written
//   fail-after-save  -> lets the real AddToRoleAsync write the role row, then reports failure
class FaultInjectingUserManager(
    IUserStore<ApplicationUser> store, IOptions<IdentityOptions> options, IPasswordHasher<ApplicationUser> hasher,
    IEnumerable<IUserValidator<ApplicationUser>> userValidators, IEnumerable<IPasswordValidator<ApplicationUser>> passwordValidators,
    ILookupNormalizer normalizer, IdentityErrorDescriber errors, IServiceProvider services, ILogger<UserManager<ApplicationUser>> logger)
    : UserManager<ApplicationUser>(store, options, hasher, userValidators, passwordValidators, normalizer, errors, services, logger)
{
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Faults = new();
    public static readonly System.Collections.Concurrent.ConcurrentBag<string> Injected = new();

    public override async Task<IdentityResult> AddToRoleAsync(ApplicationUser user, string role)
    {
        var key = (user.Email ?? "").ToUpperInvariant();

        if (!Faults.TryGetValue(key, out var mode))
        {
            return await base.AddToRoleAsync(user, role);
        }

        Injected.Add(key);

        if (mode == "throw")
        {
            throw new InvalidOperationException("harness: injected role assignment exception");
        }

        if (mode == "fail-after-save")
        {
            var saved = await base.AddToRoleAsync(user, role);
            if (!saved.Succeeded) throw new InvalidOperationException("harness: the real role assignment failed unexpectedly");
        }

        return IdentityResult.Failed(new IdentityError { Code = "HarnessInjected", Description = "harness: injected role assignment failure" });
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

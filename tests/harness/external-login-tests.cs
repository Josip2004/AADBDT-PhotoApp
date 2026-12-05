#:sdk Microsoft.NET.Sdk.Web
#:project ../../backend/PhotoApp.Api/PhotoApp.Api.csproj
#:property NoWarn=NU1903
#:property PublishAot=false

// Steps 9A.3-9A.4: ExternalLoginService and the external sign-in endpoints against the DISPOSABLE test database only (started by tests/scripts/run-tests.sh,
// suite "login-harness", after a fresh database with migrations and seed.sql).
// Part 1 uses the real ExternalLoginService, UserManager, SignInManager and SubscriptionService directly; every
// ExternalIdentity is built here, as the adapters would build it.
// Part 2 (Step 9A.4) starts a local HTTP server on 127.0.0.1 with the real controllers and the real authentication
// setup with FAKE Google/GitHub credentials; every provider request goes to FakeProvider in this process (no network).
// The guard at the bottom is a copy of the one in activation-tests.cs; safety.test.mjs checks both copies.
using System.Data.Common;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using PhotoApp.Api.Controllers;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using PhotoApp.Api.Activity;
using PhotoApp.Api.Auth;
using PhotoApp.Api.Data;
using PhotoApp.Api.Models;
using PhotoApp.Api.Subscription;

string cs, uploads;
try
{
    (cs, uploads, _) = await HarnessGuard.VerifyAsync();
}
catch (HarnessGuardException error)
{
    Console.WriteLine($"REFUSED: {error.Message}");
    return 2;
}

int pass = 0, fail = 0;
void Check(string name, bool ok, string detail = "") { if (ok) pass++; else fail++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(!ok && detail != "" ? "  -> " + detail : "")}"); }
void Section(string name) => Console.WriteLine($"\n== {name}");
// Observations: printed and listed at the end, never counted as passed or failed. They record behaviour that is
// reported as a finding instead of being asserted (see the Step 9A.4 report).

// One failing section must not hide the others: an exception ends only its own section, as a failed check
// with the exception type and message (application messages only; no secrets are involved here).
async Task Run(string name, Func<Task> body)
{
    Section(name);
    try { await body(); }
    catch (Exception error) { Check($"{name}: section completed without an exception", false, $"{error.GetType().Name}: {error.Message}"); }
}

async Task<string> Sql(string query)
{
    await using var c = new NpgsqlConnection(cs); await c.OpenAsync();
    await using var cmd = new NpgsqlCommand(query, c);
    return Convert.ToString(await cmd.ExecuteScalarAsync()) ?? "";
}

var failures = new FailureHooks();

// The same Identity setup as Program.cs (password rules, unique email, roles, EF stores, sign-in manager).
var services = new ServiceCollection();
services.AddLogging();
services.AddHttpContextAccessor();
services.AddDbContext<AppDbContext>(o => o.UseNpgsql(cs).AddInterceptors(failures));
services.AddIdentityCore<ApplicationUser>(options =>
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
    .AddSignInManager();
services.AddAuthentication();
services.AddSingleton<ISubscriptionStrategy, FreeStrategy>();
services.AddSingleton<ISubscriptionStrategy, ProStrategy>();
services.AddSingleton<ISubscriptionStrategy, GoldStrategy>();
// SubscriptionService publishes activities, as in the API (Observer pattern). Here a recording observer
// only keeps them in memory, like activation-tests.cs does.
services.AddSingleton<IActivityObserver>(new RecordingObserver());
services.AddScoped<ActivityPublisher>();
services.AddScoped<SubscriptionService>();
services.AddScoped<ExternalLoginService>();
// Test-only: an extra Identity validator that returns chosen error codes for chosen emails (see the class below).
services.AddScoped<IUserValidator<ApplicationUser>, ScriptedUserValidator>();
#pragma warning disable ASP0000 // a plain service provider; this harness has no web host
await using var provider = services.BuildServiceProvider();
#pragma warning restore ASP0000

Check("connected to the disposable database", await Sql("SELECT current_database()") == "photoapp_regression_test");

// The roles the API creates at startup.
await using (var scope = provider.CreateAsyncScope())
{
    var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
    foreach (var role in new[] { "User", "Admin" })
    {
        if (!await roles.RoleExistsAsync(role)) await roles.CreateAsync(new IdentityRole(role));
    }
}

// Each call gets its own scope (its own DbContext), like a separate HTTP request.
async Task<ExternalLoginResult> Service(Func<ExternalLoginService, Task<ExternalLoginResult>> call)
{
    await using var scope = provider.CreateAsyncScope();
    scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>().HttpContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
    return await call(scope.ServiceProvider.GetRequiredService<ExternalLoginService>());
}
Task<ExternalLoginResult> Find(ExternalIdentity i) => Service(s => s.FindAsync(i));
Task<ExternalLoginResult> Register(ExternalIdentity i, string? package) => Service(s => s.RegisterAsync(i, package));
Task<ExternalLoginResult> Link(ExternalIdentity i, string? password) => Service(s => s.LinkAsync(i, password));

var run = Guid.NewGuid().ToString("N")[..6];
var counter = 0;
string NewEmail(string name) => $"{name}-{run}-{Interlocked.Increment(ref counter)}@test.local";
string NewKey() => Random.Shared.NextInt64(1_000_000_000, 9_000_000_000).ToString();
ExternalIdentity Google(string key, string? email, bool verified = true) => new("Google", key, email, verified && email is not null, "Google User");
ExternalIdentity GitHub(string key, string? email, bool verified = true) => new("GitHub", key, email, verified && email is not null, "octocat");

async Task<string> LocalUser(string email, string package = "FREE", bool admin = false, string password = "Test1234")
{
    await using var scope = provider.CreateAsyncScope();
    var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    var user = new ApplicationUser { UserName = email, Email = email, CurrentPackage = package };
    var created = await users.CreateAsync(user, password);
    if (!created.Succeeded) throw new InvalidOperationException("test user not created");
    await users.AddToRoleAsync(user, "User");
    if (admin) await users.AddToRoleAsync(user, "Admin");
    return user.Id;
}

Task<string> UserCount(string email) => Sql($"""SELECT count(*) FROM "AspNetUsers" WHERE "NormalizedEmail" = upper('{email}')""");
Task<string> UserIdByEmail(string email) => Sql($"""SELECT coalesce(min("Id"), '') FROM "AspNetUsers" WHERE "NormalizedEmail" = upper('{email}')""");
Task<string> Roles(string userId) => Sql($"""SELECT coalesce(string_agg(r."Name", ',' ORDER BY r."Name"), '') FROM "AspNetUserRoles" ur JOIN "AspNetRoles" r ON r."Id" = ur."RoleId" WHERE ur."UserId" = '{userId}'""");
Task<string> Logins(string userId) => Sql($"""SELECT coalesce(string_agg("LoginProvider" || ':' || "ProviderKey" || ':' || coalesce("ProviderDisplayName", ''), ',' ORDER BY "LoginProvider"), '') FROM "AspNetUserLogins" WHERE "UserId" = '{userId}'""");
Task<string> LoginCount(string provider, string key) => Sql($"""SELECT count(*) FROM "AspNetUserLogins" WHERE "LoginProvider" = '{provider}' AND "ProviderKey" = '{key}'""");
Task<string> Row(string userId) => Sql($"""
    SELECT "UserName" || '|' || "Email" || '|' || "EmailConfirmed" || '|' || ("PasswordHash" IS NULL) || '|' || "CurrentPackage" || '|' ||
           coalesce("PendingPackage", '-') || '|' || coalesce("PendingPackageEffectiveAtUtc"::text, '-') || '|' || coalesce("LastPackageChangeRequestAtUtc"::text, '-') || '|' ||
           "LockoutEnabled" || '|' || "AccessFailedCount" || '|' || ("SecurityStamp" IS NOT NULL)
    FROM "AspNetUsers" WHERE "Id" = '{userId}'
    """);
Task<string> Orphans() => Sql("""
    SELECT (SELECT count(*) FROM "AspNetUsers" u WHERE NOT EXISTS (SELECT 1 FROM "AspNetUserRoles" ur WHERE ur."UserId" = u."Id") AND u."UserName" LIKE '%@test.local')
         + (SELECT count(*) FROM "AspNetUserLogins" l WHERE NOT EXISTS (SELECT 1 FROM "AspNetUsers" u WHERE u."Id" = l."UserId"))
    """);

// =====================================================================================
await Run("New external users: registration with each package", async () =>
{
    foreach (var package in new[] { "FREE", "PRO", "GOLD" })
    {
        var email = NewEmail("new-" + package.ToLowerInvariant());
        var identity = Google(NewKey(), email);
        var found = await Find(identity);
        Check($"{package}: an unknown identity with a new verified email needs registration", found.Status == ExternalLoginStatus.RegistrationRequired && found.User is null, found.Status.ToString());
        Check($"{package}: finding changed nothing", await UserCount(email) == "0");
        var registered = await Register(identity, package);
        Check($"{package}: registered", registered.Status == ExternalLoginStatus.Registered && registered.User is not null, registered.Status.ToString());
        var id = await UserIdByEmail(email);
        Check($"{package}: user name = email, email confirmed, no password, package {package}, lockout enabled, security stamp set",
            await Row(id) == $"{email}|{email}|true|true|{package}|-|-|-|true|0|true", await Row(id));
        Check($"{package}: only the User role", await Roles(id) == "User", await Roles(id));
        Check($"{package}: exactly one external login with the stable key", await Logins(id) == $"Google:{identity.ProviderKey}:Google", await Logins(id));
    }
});

await Run("Package validation", async () =>
{
    foreach (var package in new[] { "PLATINUM", "free", "", null })
    {
        var email = NewEmail("badpkg");
        var result = await Register(Google(NewKey(), email), package);
        Check($"package {(package is null ? "missing" : $"\"{package}\"")}: refused, nothing created", result.Status == ExternalLoginStatus.InvalidPackage && await UserCount(email) == "0", result.Status.ToString());
    }
});

await Run("Returning linked users are found by the stable provider key", async () =>
{
    var retEmail = NewEmail("returning");
    var retKey = NewKey();
    var retRegistered = await Register(GitHub(retKey, retEmail), "PRO");
    var retId = retRegistered.User?.Id ?? "";
    var again = await Find(GitHub(retKey, retEmail));
    Check("same identity: signed in as the same user", again.Status == ExternalLoginStatus.SignedIn && again.User?.Id == retId, again.Status.ToString());
    var changedEmail = await Find(GitHub(retKey, NewEmail("changed")));
    Check("provider email changed: still the same user", changedEmail.Status == ExternalLoginStatus.SignedIn && changedEmail.User?.Id == retId, changedEmail.Status.ToString());
    var noEmail = await Find(GitHub(retKey, null));
    Check("provider email unavailable: still the same user", noEmail.Status == ExternalLoginStatus.SignedIn && noEmail.User?.Id == retId, noEmail.Status.ToString());
    var unverified = await Find(GitHub(retKey, retEmail, verified: false));
    Check("provider email no longer verified: still the same user", unverified.Status == ExternalLoginStatus.SignedIn && unverified.User?.Id == retId);
    Check("the PhotoApp email was not changed to follow the provider", (await Row(retId)).StartsWith($"{retEmail}|{retEmail}|"), await Row(retId));
    var otherProvider = await Find(Google(retKey, retEmail));
    Check("the same key from the other provider is a different identity (not signed in as this user)", otherProvider.Status != ExternalLoginStatus.SignedIn && otherProvider.User is null, otherProvider.Status.ToString());
    var registerAgain = await Register(GitHub(retKey, retEmail), "GOLD");
    Check("registering an already linked identity again: AlreadyLinked, nothing changed",
        registerAgain.Status == ExternalLoginStatus.AlreadyLinked && await UserCount(retEmail) == "1" && await LoginCount("GitHub", retKey) == "1" && (await Row(retId)).Contains("|PRO|"), registerAgain.Status.ToString());
    await Sql($"""UPDATE "AspNetUsers" SET "LockoutEnd" = now() + interval '1 hour' WHERE "Id" = '{retId}'""");
    var lockedReturning = await Find(GitHub(retKey, retEmail));
    Check("a locked-out linked user is not signed in (Identity restriction respected)", lockedReturning.Status == ExternalLoginStatus.LockedOut && lockedReturning.User is null, lockedReturning.Status.ToString());
    await Sql($"""UPDATE "AspNetUsers" SET "LockoutEnd" = NULL WHERE "Id" = '{retId}'""");
});

await Run("Unusable emails for new accounts and links", async () =>
{
    foreach (var (name, identity) in new[]
    {
        ("no email", GitHub(NewKey(), null)),
        ("unverified email", Google(NewKey(), NewEmail("unverified"), verified: false)),
        ("GitHub noreply address", GitHub(NewKey(), $"12345+octo-{run}@users.noreply.github.com")),
        ("GitHub noreply address in capitals", GitHub(NewKey(), $"12345+OCTO-{run}@USERS.NOREPLY.GITHUB.COM")),
    })
    {
        var expected = identity.Email is null ? ExternalLoginStatus.EmailUnavailable : !identity.EmailVerified ? ExternalLoginStatus.EmailNotVerified : ExternalLoginStatus.EmailNotAllowed;
        var f = await Find(identity);
        var r = await Register(identity, "FREE");
        var l = await Link(identity, "Test1234");
        Check($"{name}: find, register and link all refused with {expected}", f.Status == expected && r.Status == expected && l.Status == expected, $"{f.Status} {r.Status} {l.Status}");
        Check($"{name}: no user and no login created", (identity.Email is null || await UserCount(identity.Email) == "0") && await LoginCount(identity.Provider, identity.ProviderKey) == "0");
    }
});

await Run("Existing password account with the same email: never linked automatically", async () =>
{
    var localEmail = NewEmail("local");
    var localId = await LocalUser(localEmail, "PRO");
    await Sql($"""UPDATE "AspNetUsers" SET "PendingPackage" = 'GOLD', "PendingPackageEffectiveAtUtc" = '2027-01-01 00:00:00', "LastPackageChangeRequestAtUtc" = '2026-12-01 10:00:00' WHERE "Id" = '{localId}'""");
    var localBefore = await Row(localId);
    var localGoogle = Google(NewKey(), localEmail);
    var localFound = await Find(localGoogle);
    Check("find: LinkRequired (a password is needed), no user returned", localFound.Status == ExternalLoginStatus.LinkRequired && localFound.User is null, localFound.Status.ToString());
    var upper = await Find(Google(NewKey(), localEmail.ToUpperInvariant()));
    Check("the same email in capitals is the same account: LinkRequired", upper.Status == ExternalLoginStatus.LinkRequired, upper.Status.ToString());
    var localRegister = await Register(localGoogle, "GOLD");
    Check("register: refused with LinkRequired, no second account, no login",
        localRegister.Status == ExternalLoginStatus.LinkRequired && await UserCount(localEmail) == "1" && await Logins(localId) == "", localRegister.Status.ToString());
    var wrong = await Link(localGoogle, "WrongPass1");
    Check("link with a wrong password: refused, no login", wrong.Status == ExternalLoginStatus.WrongPassword && await Logins(localId) == "", wrong.Status.ToString());
    Check("the failed attempt was counted (Identity lockout)", (await Row(localId)).Split('|')[9] == "1", await Row(localId));
    var empty = await Link(localGoogle, "");
    Check("link with an empty password: refused", empty.Status == ExternalLoginStatus.WrongPassword && await Logins(localId) == "");
    var linked = await Link(localGoogle, "Test1234");
    Check("link with the correct password: linked to that account", linked.Status == ExternalLoginStatus.Linked && linked.User?.Id == localId, linked.Status.ToString());
    Check("one Google login on the account", await Logins(localId) == $"Google:{localGoogle.ProviderKey}:Google", await Logins(localId));
    var localAfter = await Row(localId);
    Check("email, package, pending package and change time unchanged; failed-attempt counter reset",
        localAfter == localBefore.Replace("|true|1|true", "|true|0|true") && localAfter.Contains("|PRO|GOLD|2027-01-01 00:00:00") && localAfter.Contains("|2026-12-01 10:00:00"), $"{localBefore} -> {localAfter}");
    Check("roles unchanged (User only)", await Roles(localId) == "User");
    Check("still has its password (password login keeps working)", localAfter.Split('|')[3] == "false");
    var afterLink = await Find(localGoogle);
    Check("the linked identity now signs in as that account", afterLink.Status == ExternalLoginStatus.SignedIn && afterLink.User?.Id == localId);
    var linkAgain = await Link(localGoogle, "Test1234");
    Check("linking the same identity again: AlreadyLinked", linkAgain.Status == ExternalLoginStatus.AlreadyLinked && await LoginCount("Google", localGoogle.ProviderKey) == "1");
    var secondGoogle = await Link(Google(NewKey(), localEmail), "Test1234");
    Check("a second, different Google account for the same user: refused", secondGoogle.Status == ExternalLoginStatus.ProviderAlreadyLinkedToAccount && (await Logins(localId)).Split(',').Length == 1, secondGoogle.Status.ToString());
    var gitHubToo = await Link(GitHub(NewKey(), localEmail), "Test1234");
    Check("a GitHub account in addition to Google: linked (one login per provider)", gitHubToo.Status == ExternalLoginStatus.Linked && (await Logins(localId)).Split(',').Length == 2, await Logins(localId));
});

await Run("Lockout during linking", async () =>
{
    var lockEmail = NewEmail("lockout");
    var lockId = await LocalUser(lockEmail);
    var lockIdentity = Google(NewKey(), lockEmail);
    var lastWrong = ExternalLoginStatus.WrongPassword;
    for (var i = 0; i < 5; i++) lastWrong = (await Link(lockIdentity, "WrongPass1")).Status;
    Check("the fifth wrong password locks the account", lastWrong == ExternalLoginStatus.LockedOut, lastWrong.ToString());
    var lockedCorrect = await Link(lockIdentity, "Test1234");
    Check("while locked, even the correct password does not link", lockedCorrect.Status == ExternalLoginStatus.LockedOut && await Logins(lockId) == "", lockedCorrect.Status.ToString());
    Check("the lockout is stored on the account (it also blocks normal login)", await Sql($"""SELECT ("LockoutEnd" > now())::text FROM "AspNetUsers" WHERE "Id" = '{lockId}'""") == "true");
});

await Run("Passwordless account with the same email", async () =>
{
    var gitHubOnlyEmail = NewEmail("githubonly");
    var gitHubOnly = await Register(GitHub(NewKey(), gitHubOnlyEmail), "FREE");
    var gitHubOnlyId = gitHubOnly.User?.Id ?? "";
    var collision = Google(NewKey(), gitHubOnlyEmail);
    var cf = await Find(collision);
    var cr = await Register(collision, "FREE");
    var cl = await Link(collision, "Test1234");
    Check("find, register and link are all refused with PasswordlessAccountExists",
        cf.Status == ExternalLoginStatus.PasswordlessAccountExists && cr.Status == ExternalLoginStatus.PasswordlessAccountExists && cl.Status == ExternalLoginStatus.PasswordlessAccountExists,
        $"{cf.Status} {cr.Status} {cl.Status}");
    Check("the passwordless account keeps only its GitHub login", (await Logins(gitHubOnlyId)).StartsWith("GitHub:") && !(await Logins(gitHubOnlyId)).Contains("Google"));
});

await Run("Admin account: linking never changes privileges", async () =>
{
    var adminEmail = NewEmail("admin");
    var adminId = await LocalUser(adminEmail, "GOLD", admin: true);
    var adminLinked = await Link(GitHub(NewKey(), adminEmail), "Test1234");
    Check("an admin can link with the correct password", adminLinked.Status == ExternalLoginStatus.Linked, adminLinked.Status.ToString());
    Check("roles are still exactly Admin and User", await Roles(adminId) == "Admin,User", await Roles(adminId));
    Check("the package is unchanged", (await Row(adminId)).Contains("|GOLD|"));
    var userEmail = NewEmail("plainuser");
    var userId = await LocalUser(userEmail);
    await Link(Google(NewKey(), userEmail), "Test1234");
    Check("a normal user who links stays a normal user (no Admin)", await Roles(userId) == "User");
    Check("no externally registered account has the Admin role",
        await Sql("""SELECT count(*) FROM "AspNetUsers" u JOIN "AspNetUserRoles" ur ON ur."UserId" = u."Id" JOIN "AspNetRoles" r ON r."Id" = ur."RoleId" WHERE u."PasswordHash" IS NULL AND r."Name" = 'Admin'""") == "0");
});

await Run("A provider identity belongs to one account only", async () =>
{
    var ownerEmail = NewEmail("owner");
    var sharedKey = NewKey();
    var owner = await Register(Google(sharedKey, ownerEmail), "FREE");
    var victimEmail = NewEmail("victim");
    var victimId = await LocalUser(victimEmail);
    var hijack = await Link(Google(sharedKey, victimEmail), "Test1234");
    Check("an identity already linked to another account cannot be linked again", hijack.Status == ExternalLoginStatus.AlreadyLinked && await Logins(victimId) == "", hijack.Status.ToString());
    Check("still exactly one login for that identity, on its owner", await LoginCount("Google", sharedKey) == "1" && (await Logins(owner.User?.Id ?? "")).Contains(sharedKey));
});

await Run("Concurrency: many requests at the same moment", async () =>
{
    var raceEmail = NewEmail("race");
    var raceIdentity = Google(NewKey(), raceEmail);
    var raceResults = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => Register(raceIdentity, "PRO"))));
    var raceStatuses = string.Join(",", raceResults.Select(r => r.Status).Order());
    Check("12 concurrent registrations of one identity: exactly one Registered", raceResults.Count(r => r.Status == ExternalLoginStatus.Registered) == 1, raceStatuses);
    Check("the others are refused (Conflict, AlreadyLinked, PasswordlessAccountExists)", raceResults.All(r => r.Status is ExternalLoginStatus.Registered or ExternalLoginStatus.Conflict or ExternalLoginStatus.AlreadyLinked or ExternalLoginStatus.PasswordlessAccountExists), raceStatuses);
    var raceId = await UserIdByEmail(raceEmail);
    Check("exactly one user, one login and one role membership", await UserCount(raceEmail) == "1" && await LoginCount("Google", raceIdentity.ProviderKey) == "1" && await Roles(raceId) == "User", $"{await UserCount(raceEmail)} {await LoginCount("Google", raceIdentity.ProviderKey)} {await Roles(raceId)}");

    var twoEmail = NewEmail("twoproviders");
    var twoResults = await Task.WhenAll(
        Enumerable.Range(0, 6).Select(i => Task.Run(() => Register(i % 2 == 0 ? Google("g" + run, twoEmail) : GitHub("h" + run, twoEmail), "FREE"))));
    Check("concurrent Google and GitHub registrations with the same email: exactly one account", twoResults.Count(r => r.Status == ExternalLoginStatus.Registered) == 1 && await UserCount(twoEmail) == "1",
        string.Join(",", twoResults.Select(r => r.Status)));
    var twoId = await UserIdByEmail(twoEmail);
    Check("that account has exactly one login (the winner's)", (await Logins(twoId)).Split(',', StringSplitOptions.RemoveEmptyEntries).Length == 1, await Logins(twoId));

    var linkRaceEmail = NewEmail("linkrace");
    var linkRaceId = await LocalUser(linkRaceEmail, "GOLD");
    var linkRaceBefore = await Row(linkRaceId);
    var linkRaceIdentity = GitHub(NewKey(), linkRaceEmail);
    var linkResults = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => Link(linkRaceIdentity, "Test1234"))));
    Check("12 concurrent links of one identity: exactly one Linked, the rest AlreadyLinked or Conflict",
        linkResults.Count(r => r.Status == ExternalLoginStatus.Linked) == 1 && linkResults.All(r => r.Status is ExternalLoginStatus.Linked or ExternalLoginStatus.AlreadyLinked or ExternalLoginStatus.Conflict),
        string.Join(",", linkResults.Select(r => r.Status).Order()));
    Check("exactly one login; the account row is unchanged", await LoginCount("GitHub", linkRaceIdentity.ProviderKey) == "1" && await Row(linkRaceId) == linkRaceBefore, await Row(linkRaceId));

    var mixedEmail = NewEmail("mixed");
    var mixedId = await LocalUser(mixedEmail);
    var mixedResults = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => i % 2 == 0 ? Link(Google("m" + run, mixedEmail), "Test1234") : Register(Google("m" + run, mixedEmail), "PRO"))));
    Check("concurrent link and register of one identity: one link, no second account",
        mixedResults.Count(r => r.Status == ExternalLoginStatus.Linked) == 1 && mixedResults.All(r => r.Status != ExternalLoginStatus.Registered) && await UserCount(mixedEmail) == "1" && await LoginCount("Google", "m" + run) == "1",
        string.Join(",", mixedResults.Select(r => r.Status)));
    Check("no orphaned users or logins anywhere", await Orphans() == "0", await Orphans());
});

await Run("Rollback after a forced failure", async () =>
{
    async Task<string?> Throws(Func<Task> action)
    {
        try { await action(); return null; } catch (Exception error) { return error.GetType().Name; }
    }
    foreach (var table in new[] { "AspNetUserRoles", "AspNetUserLogins" })
    {
        var email = NewEmail("rollback");
        var identity = Google(NewKey(), email);
        failures.FailInsertInto = table;
        var error = await Throws(() => Register(identity, "GOLD"));
        failures.FailInsertInto = null;
        Check($"registration fails when the {table} insert fails", error is not null && failures.Fired, error ?? "no exception");
        Check($"after the {table} failure: no user, no role membership, no login", await UserCount(email) == "0" && await LoginCount("Google", identity.ProviderKey) == "0" && await Orphans() == "0");
        var retry = await Register(identity, "GOLD");
        Check($"after the {table} failure the same registration works", retry.Status == ExternalLoginStatus.Registered && await Roles(retry.User?.Id ?? "") == "User" && await LoginCount("Google", identity.ProviderKey) == "1", retry.Status.ToString());
    }
    var rbEmail = NewEmail("linkrollback");
    var rbId = await LocalUser(rbEmail, "PRO");
    var rbBefore = await Row(rbId);
    var rbIdentity = GitHub(NewKey(), rbEmail);
    failures.FailInsertInto = "AspNetUserLogins";
    var rbError = await Throws(() => Link(rbIdentity, "Test1234"));
    failures.FailInsertInto = null;
    Check("linking fails when the login insert fails", rbError is not null && failures.Fired, rbError ?? "no exception");
    Check("after the failed link: no login and the account row unchanged", await Logins(rbId) == "" && await Row(rbId) == rbBefore, await Row(rbId));
    var rbRetry = await Link(rbIdentity, "Test1234");
    Check("after the failure the same link works", rbRetry.Status == ExternalLoginStatus.Linked && await LoginCount("GitHub", rbIdentity.ProviderKey) == "1");
    Check("still no orphaned users or logins", await Orphans() == "0");
});

await Run("Local password registration data is untouched", async () =>
{
    Check("the seeded synthetic user (no password) still has no external login and no password",
        await Sql("""SELECT count(*) FROM "AspNetUsers" u WHERE u."UserName" NOT LIKE '%@test.local' AND (u."PasswordHash" IS NOT NULL OR EXISTS (SELECT 1 FROM "AspNetUserLogins" l WHERE l."UserId" = u."Id"))""") == "0");
});


await Run("Identity error classification (expected vs unexpected codes)", async () =>
{
    async Task<(ExternalLoginResult? Result, Exception? Error)> Try(Func<Task<ExternalLoginResult>> call)
    {
        try { return (await call(), null); } catch (Exception error) { return (null, error); }
    }

    var cases = new (string Name, string[] Codes, ExternalLoginStatus? Expected)[]
    {
        ("only InvalidEmail", ["InvalidEmail"], ExternalLoginStatus.EmailNotAllowed),
        ("only DuplicateEmail and DuplicateUserName", ["DuplicateEmail", "DuplicateUserName"], ExternalLoginStatus.Conflict),
        ("an unexpected code", ["TestUnexpected"], null),
        ("InvalidEmail mixed with an unexpected code", ["InvalidEmail", "TestUnexpected"], null),
        ("DuplicateEmail mixed with an unexpected code", ["DuplicateEmail", "TestUnexpected"], null),
    };
    foreach (var (name, codes, expected) in cases)
    {
        var email = NewEmail("create-codes");
        ScriptedUserValidator.CreateFailures[email.ToUpperInvariant()] = codes;
        var identity = Google(NewKey(), email);
        var (result, error) = await Try(() => Register(identity, "FREE"));
        ScriptedUserValidator.CreateFailures.Clear();
        Check(expected is null ? $"user creation with {name}: thrown as unexpected, not a normal result" : $"user creation with {name}: {expected}",
            expected is null ? error is ExternalLoginException && result is null : error is null && result?.Status == expected,
            error is null ? result?.Status.ToString() ?? "" : $"{error.GetType().Name}: {error.Message}");
        if (error is not null)
        {
            Check($"user creation with {name}: the exception text holds only Identity codes (no email, no key)", !error.Message.Contains('@') && !error.Message.Contains(identity.ProviderKey), error.Message);
        }
        Check($"user creation with {name}: nothing saved", await UserCount(email) == "0" && await LoginCount("Google", identity.ProviderKey) == "0");
    }

    foreach (var (name, codes, expected) in new (string, string[], ExternalLoginStatus?)[]
    {
        ("only LoginAlreadyAssociated", ["LoginAlreadyAssociated"], ExternalLoginStatus.Conflict),
        ("an unexpected code", ["TestUnexpected"], null),
        ("LoginAlreadyAssociated mixed with an unexpected code", ["LoginAlreadyAssociated", "TestUnexpected"], null),
    })
    {
        var email = NewEmail("login-codes");
        ScriptedUserValidator.LoginFailures[email.ToUpperInvariant()] = codes;
        var identity = GitHub(NewKey(), email);
        var (result, error) = await Try(() => Register(identity, "PRO"));
        ScriptedUserValidator.LoginFailures.Clear();
        Check(expected is null ? $"registration, login association with {name}: thrown as unexpected" : $"registration, login association with {name}: {expected}",
            expected is null ? error is ExternalLoginException : error is null && result?.Status == expected,
            error is null ? result?.Status.ToString() ?? "" : $"{error.GetType().Name}: {error.Message}");
        Check($"registration, login association with {name}: full rollback (no user, role or login)",
            await UserCount(email) == "0" && await LoginCount("GitHub", identity.ProviderKey) == "0" && await Orphans() == "0");
    }

    foreach (var (name, codes, expected) in new (string, string[], ExternalLoginStatus?)[]
    {
        ("an unexpected code", ["TestUnexpected"], null),
        ("LoginAlreadyAssociated mixed with an unexpected code", ["LoginAlreadyAssociated", "TestUnexpected"], null),
        ("only LoginAlreadyAssociated", ["LoginAlreadyAssociated"], ExternalLoginStatus.Conflict),
    })
    {
        var email = NewEmail("link-codes");
        var id = await LocalUser(email, "GOLD");
        var before = await Row(id);
        ScriptedUserValidator.LoginFailures[email.ToUpperInvariant()] = codes;
        var identity = Google(NewKey(), email);
        var (result, error) = await Try(() => Link(identity, "Test1234"));
        ScriptedUserValidator.LoginFailures.Clear();
        Check(expected is null ? $"linking, login association with {name}: thrown as unexpected" : $"linking, login association with {name}: {expected}",
            expected is null ? error is ExternalLoginException : error is null && result?.Status == expected,
            error is null ? result?.Status.ToString() ?? "" : $"{error.GetType().Name}: {error.Message}");
        Check($"linking, login association with {name}: no login, account row and roles unchanged",
            await Logins(id) == "" && await Row(id) == before && await Roles(id) == "User", await Row(id));
    }
});

await Run("Concurrent administrator email change during linking", async () =>
{
    // The real admin command (UpdateUserCommand) changes the email in its own transaction exactly between the
    // service's email lookup and its row lock: the worst possible moment.
    async Task AdminChangesEmail(string userId, string newEmail)
    {
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var command = new PhotoApp.Api.Admin.Commands.UpdateUserCommand(userId, new PhotoApp.Api.DTOs.AdminUpdateUserRequest { Email = newEmail },
            sp.GetRequiredService<UserManager<ApplicationUser>>(), sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<SubscriptionService>());
        var result = await command.ExecuteAsync();
        if (!result.Succeeded) throw new InvalidOperationException("admin email change failed in the test");
    }

    var email = NewEmail("adminrace");
    var id = await LocalUser(email, "PRO");
    var newEmail = NewEmail("adminrace-new");
    var identity = Google(NewKey(), email);
    failures.BeforeFirstLock = () => AdminChangesEmail(id, newEmail);
    var raced = await Link(identity, "Test1234");
    var hookRan = failures.BeforeFirstLock is null;
    failures.BeforeFirstLock = null;
    Check("the admin change really happened between lookup and lock", hookRan && (await Row(id)).StartsWith($"{newEmail}|{newEmail}|"), await Row(id));
    Check("linking returns AccountChanged", raced.Status == ExternalLoginStatus.AccountChanged, raced.Status.ToString());
    Check("no external login was attached to the account with the new email", await Logins(id) == "" && await LoginCount("Google", identity.ProviderKey) == "0");
    Check("roles and package unchanged; no failed attempt counted", await Roles(id) == "User" && (await Row(id)).Contains("|PRO|") && (await Row(id)).Split('|')[9] == "0", await Row(id));
    var oldEmailNow = await Find(identity);
    Check("afterwards the old email belongs to no account: registration required", oldEmailNow.Status == ExternalLoginStatus.RegistrationRequired, oldEmailNow.Status.ToString());

    var caseEmail = NewEmail("casechange");
    var caseId = await LocalUser(caseEmail);
    var caseIdentity = GitHub(NewKey(), caseEmail);
    failures.BeforeFirstLock = () => AdminChangesEmail(caseId, caseEmail.ToUpperInvariant());
    var caseResult = await Link(caseIdentity, "Test1234");
    failures.BeforeFirstLock = null;
    Check("an admin change of only the letter case keeps the same normalized email: linked", caseResult.Status == ExternalLoginStatus.Linked && await Logins(caseId) != "", caseResult.Status.ToString());

    var upperEmail = NewEmail("upperprovider");
    var upperId = await LocalUser(upperEmail);
    var upperResult = await Link(Google(NewKey(), upperEmail.ToUpperInvariant()), "Test1234");
    Check("provider email in capitals matches the account after locking (normalized comparison): linked", upperResult.Status == ExternalLoginStatus.Linked && await Logins(upperId) != "", upperResult.Status.ToString());
});


// =====================================================================================
// Step 9A.4: the REAL external sign-in endpoints over HTTP, with the real controllers, the same middleware order as
// Program.cs, the real activity observers (ActivityLogs in the disposable database and the application log), the real
// ExternalLoginService and this disposable database. Google and GitHub are replaced by FakeProvider inside this
// process: fake credentials, no network. The clock is a ManualClock, so expiry can be tested without waiting.
const string Frontend = "http://localhost:5173";
const string FakeAccessToken = "harness-fake-provider-access-token-not-real";
var clock = new ManualClock(DateTimeOffset.UtcNow);
var fake = new FakeProvider();
var logs = new CapturedLogs();
// Every sensitive value this part creates or receives, with what it is. None may appear in an answer (other than the
// token answer itself), an activity row or the application log.
var secrets = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
void Secret(string? value, string kind) { if (!string.IsNullOrEmpty(value) && value.Length >= 6) secrets.TryAdd(value, kind); }
var rawMarker = $"raw-provider-response-marker-{run}";
Secret(FakeAccessToken, "provider access token");
Secret("harness-fake-secret-not-real", "client secret");
Secret(rawMarker, "raw provider response");
var externalTokenReplies = new System.Collections.Concurrent.ConcurrentBag<Reply>();
var responseBodies = new System.Collections.Concurrent.ConcurrentBag<string>();
// Answers of /api/auth/external/* only (other endpoints, like /api/auth/me or the admin user list, show emails by design).
var externalAnswers = new System.Collections.Concurrent.ConcurrentBag<string>();

var web = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production", ContentRootPath = AppContext.BaseDirectory });
web.Configuration.Sources.Clear();
web.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    ["ExternalAuth:Enabled"] = "true",
    ["Authentication:Google:ClientId"] = "harness-fake-client.apps.googleusercontent.com",
    ["Authentication:Google:ClientSecret"] = "harness-fake-secret-not-real",
    ["Authentication:GitHub:ClientId"] = "HarnessFakeGitHubClientId",
    ["Authentication:GitHub:ClientSecret"] = "harness-fake-secret-not-real",
    // Only the verified folder inside tests/output (see HarnessGuard), never the real uploads.
    ["PhotoStorage:RootPath"] = uploads,
    // Step 9B.3: the test selects Local storage explicitly.
    ["Storage:Provider"] = "Local",
    // The same log levels as appsettings.json, so the log checks below see what the API would write.
    ["Logging:LogLevel:Default"] = "Information",
    ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning",
});
web.Logging.ClearProviders();
web.Logging.AddConfiguration(web.Configuration.GetSection("Logging"));
web.Logging.AddProvider(logs);
// A second capture with EVERY level, only to observe what would be written if someone lowered the log level.
var allLevels = new AllLevelLogs();
web.Logging.AddProvider(allLevels);
web.Logging.AddFilter<AllLevelLogs>(null, LogLevel.Trace);
web.WebHost.UseUrls("http://127.0.0.1:0");
web.Services.AddSingleton<TimeProvider>(clock);
web.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
web.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(cs).AddInterceptors(failures));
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
web.Services.AddAuthorization();
// The services of Program.cs that the controllers used here need.
web.Services.AddSingleton<ISubscriptionStrategy, FreeStrategy>();
web.Services.AddSingleton<ISubscriptionStrategy, ProStrategy>();
web.Services.AddSingleton<ISubscriptionStrategy, GoldStrategy>();
web.Services.AddScoped<SubscriptionService>();
web.Services.AddScoped<ExternalLoginService>();
web.Services.AddScoped<PhotoApp.Api.Photos.PhotoEditService>();
web.Services.AddScoped<PhotoApp.Api.Photos.PhotoDeleteService>();
web.Services.AddScoped<PhotoApp.Api.Photos.HashtagService>();
// The application's own storage registration (Step 9B.3: chosen by Storage:Provider, created by the Factory Method).
PhotoApp.Api.Photos.PhotoStorageServiceCollectionExtensions.AddPhotoStorage(web.Services, web.Configuration);
web.Services.AddScoped<PhotoApp.Api.Admin.AdminUserQueryService>();
web.Services.AddScoped<PhotoApp.Api.Admin.AdminPhotoQueryService>();
web.Services.AddScoped<PhotoApp.Api.Admin.AdminCommandFactory>();
web.Services.AddScoped<PhotoApp.Api.Admin.AdminCommandInvoker>();
web.Services.AddScoped<PhotoApp.Api.Admin.AdminActivityQueryService>();
web.Services.AddScoped<PhotoApp.Api.Admin.AdminUserStatisticsService>();
web.Services.AddScoped<IActivityObserver, DatabaseActivityObserver>();
web.Services.AddScoped<IActivityObserver, ApplicationLogObserver>();
web.Services.AddScoped<ActivityPublisher>();
web.Services.AddControllers().ConfigureApplicationPartManager(manager =>
{
    if (!manager.ApplicationParts.Any(part => part.Name == typeof(ExternalAuthController).Assembly.GetName().Name))
    {
        manager.ApplicationParts.Add(new AssemblyPart(typeof(ExternalAuthController).Assembly));
    }
});
web.Services.AddPhotoAppCors(Frontend);
// Every request a provider handler sends (token exchange, user information, GitHub emails) stays in this process.
web.Services.PostConfigure<GoogleOptions>("Google", o => o.Backchannel = new HttpClient(fake));
web.Services.PostConfigure<OAuthOptions>("GitHub", o => o.Backchannel = new HttpClient(fake));

var api = web.Build();
// The same order as Program.cs (HTTPS redirection is left out: this test server has no HTTPS port).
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
// Test-only: which claims the signed-in bearer principal has (types and role values only).
api.MapGet("/harness/claims", (ClaimsPrincipal user) => Results.Ok(new
{
    types = user.Claims.Select(c => c.Type).Distinct().Order().ToArray(),
    roles = user.FindAll(ClaimTypes.Role).Select(c => c.Value).Order().ToArray(),
})).RequireAuthorization();
// Test-only, under the external sign-in path: an exception with sensitive text that reaches the exception handler.
var throwSecrets = new[] { $"synthetic-escaping-secret-{run}", $"synthetic-escaping-inner-secret-{run}" };
api.MapPost("/api/auth/external/harness-throw", () =>
{
    throw new InvalidOperationException(throwSecrets[0], new HttpRequestException(throwSecrets[1]));
});
api.MapControllers();
await api.StartAsync();
var states = api.Services.GetRequiredService<ExternalAuthStateStore>();
var accessor = api.Services.GetRequiredService<IHttpContextAccessor>();
using var http = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
{
    BaseAddress = new Uri(api.Urls.Single()),
    Timeout = TimeSpan.FromSeconds(60),
};

string SetCookieOf(HttpResponseMessage r, string name) =>
    r.Headers.TryGetValues("Set-Cookie", out var values) ? values.FirstOrDefault(v => v.StartsWith(name + "=")) ?? "" : "";

bool AttemptCookieDeleted(string setCookie) => setCookie.StartsWith(ExternalSignInAttempts.CookieName + "=;") && setCookie.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase);

async Task<Reply> Send(HttpRequestMessage request, CancellationToken cancel = default)
{
    using var response = await http.SendAsync(request, cancel);
    var body = await response.Content.ReadAsStringAsync(cancel);
    responseBodies.Add(body);
    if (request.RequestUri!.ToString().Contains("/api/auth/external/")) externalAnswers.Add(body);
    var reply = new Reply((int)response.StatusCode, body, SetCookieOf(response, "PhotoApp.External"),
        response.Headers.CacheControl?.ToString() ?? "", response.Headers.Location?.ToString() ?? "", SetCookieOf(response, ExternalSignInAttempts.CookieName),
        SetCookieOf(response, AuthenticationSetup.SessionCookieName));
    if (reply.SessionCookie != "") Secret(reply.SessionCookie.Split(';')[0].Split('=', 2)[1], "application session cookie");
    if (reply.Token != "")
    {
        Secret(reply.Token, "application bearer token");
        Secret(reply.Json("refreshToken"), "application refresh token");
        if (request.RequestUri!.ToString().Contains("/api/auth/external/")) externalTokenReplies.Add(reply);
    }
    return reply;
}

Task<Reply> Post(string endpoint, string cookie, string json, CancellationToken cancel = default, string? origin = Frontend, string contentType = "application/json", bool chunked = false)
{
    // chunked: Transfer-Encoding chunked and no Content-Length, so the server only learns the size while reading.
    var request = new HttpRequestMessage(HttpMethod.Post, $"/api/auth/external/{endpoint}")
    {
        Content = chunked ? new ChunkedContent(System.Text.Encoding.UTF8.GetBytes(json)) : new StringContent(json),
    };
    if (chunked) request.Headers.TransferEncodingChunked = true;
    request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
    if (origin is not null) request.Headers.Add("Origin", origin);
    if (cookie != "") request.Headers.Add("Cookie", cookie);
    return Send(request, cancel);
}

Task<Reply> Get(string path, string? bearer = null, string cookie = "")
{
    var request = new HttpRequestMessage(HttpMethod.Get, path);
    if (bearer is not null) request.Headers.Authorization = new("Bearer", bearer);
    if (cookie != "") request.Headers.Add("Cookie", cookie);
    return Send(request);
}

string Password(string value) { Secret(value, "password"); return JsonSerializer.Serialize(new { password = value }); }
string PackageBody(string value) => JsonSerializer.Serialize(new { package = value });

// The browser's part of a provider sign-in: start, (the provider's page is skipped), the callback with a code.
// Returns the external cookie ("PhotoApp.External=...") or throws with the reason.
// The start step alone: the OAuth state, and the cookies the browser keeps for the callback (correlation and attempt).
// existingCookie: an external cookie the browser still has, sent to the start endpoint (same path).
// The start answer's external and attempt Set-Cookie headers are kept in lastStart for checks.
(string External, string Attempt) lastStart = ("", "");
async Task<(string State, string Correlation)> Start(string provider, string startQuery = "", string existingCookie = "")
{
    var request = new HttpRequestMessage(HttpMethod.Get, $"/api/auth/external/{provider.ToLowerInvariant()}/start{startQuery}");
    if (existingCookie != "") request.Headers.Add("Cookie", existingCookie);
    using var start = await http.SendAsync(request);
    if (start.StatusCode != HttpStatusCode.Redirect) throw new InvalidOperationException($"start answered {(int)start.StatusCode}");
    var state = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(start.Headers.Location!.Query)["state"].ToString();
    var correlation = start.Headers.GetValues("Set-Cookie").First(v => v.StartsWith(".AspNetCore.Correlation.")).Split(';')[0];
    var attempt = SetCookieOf(start, ExternalSignInAttempts.CookieName);
    lastStart = (SetCookieOf(start, "PhotoApp.External"), attempt);
    Secret(state, "OAuth state");
    Secret(correlation.Split('=', 2)[1], "correlation cookie");
    Secret(attempt.Split(';')[0].Split('=', 2).ElementAtOrDefault(1), "attempt cookie");
    return (state, $"{correlation}; {attempt.Split(';')[0]}");
}

Task<Reply> Callback(string provider, string query, string cookies)
{
    var request = new HttpRequestMessage(HttpMethod.Get, $"/api/auth/external/{(provider == "Google" ? "signin-google" : "signin-github")}?{query}");
    if (cookies != "") request.Headers.Add("Cookie", cookies);
    return Send(request);
}

// existingCookie: an earlier external cookie the browser still has; it goes to the callback, and to the start endpoint
// unless existingAtStart is false (to test the callback's own replacement of an existing cookie).
async Task<string> ProviderSignIn(string provider, string key, string? email, bool verified = true, string startQuery = "", string existingCookie = "", bool existingAtStart = true)
{
    Secret(key, "provider key");
    Secret(email, "email");
    var token = $$"""{"access_token":"{{FakeAccessToken}}","token_type":"Bearer","expires_in":3600}""";
    if (provider == "Google")
    {
        fake.Answer("https://oauth2.googleapis.com/token", token);
        fake.Answer("https://www.googleapis.com/oauth2/v3/userinfo", JsonSerializer.Serialize(new { sub = key, email, email_verified = verified, name = "Harness User", harness_raw = rawMarker }));
    }
    else
    {
        fake.Answer("https://github.com/login/oauth/access_token", token);
        fake.Answer(GitHubIdentityAdapter.UserEndpoint, JsonSerializer.Serialize(new { id = long.Parse(key), login = "harness-octocat", harness_raw = rawMarker }));
        fake.Answer(GitHubIdentityAdapter.EmailsEndpoint, email is null ? "[]" : JsonSerializer.Serialize(new[] { new { email, primary = true, verified } }));
    }

    var (state, correlation) = await Start(provider, startQuery, existingAtStart ? existingCookie : "");
    var code = $"harness-fake-code-{Guid.NewGuid():N}";
    Secret(code, "authorization code");
    // A browser that still has an earlier external cookie sends it to the callback too (same path).
    var callback = await Callback(provider, $"code={code}&state={Uri.EscapeDataString(state)}", existingCookie == "" ? correlation : $"{correlation}; {existingCookie}");
    var cookie = callback.ExternalCookie.Split(';')[0];
    if (callback.Location != $"{Frontend}/?externalLogin=done" || cookie.Length < 40)
    {
        throw new InvalidOperationException($"provider sign-in did not finish: {callback.Status} {callback.Location}");
    }
    Secret(cookie.Split('=', 2)[1], "external cookie");
    return cookie;
}

// The activity rows written after a given Id. The activity is saved when the request ends, which can be a moment
// after the client already has the answer, so this waits up to 10 seconds for it.
Task<string> LastActivityId() => Sql("""SELECT coalesce(max("Id"), 0) FROM "ActivityLogs" """);
async Task<string> ActivityAfter(string afterId, string action)
{
    for (var i = 0; i < 100; i++)
    {
        var row = await Sql($"""
            SELECT "Action" || '|' || coalesce("UserId", '-') || '|' || "ActorRole" || '|' || "IsSuccessful"::text || '|' || "StatusCode"::text
                   || '|' || coalesce("TargetType", '-') || '|' || coalesce("TargetId", '-') || '|' || coalesce("Details", '')
            FROM "ActivityLogs" WHERE "Id" > {afterId} AND "Action" = '{action}' ORDER BY "Id" DESC LIMIT 1
            """);
        if (row != "") return row;
        await Task.Delay(100);
    }
    return "(no activity row)";
}

async Task<(string Id, string Email, string[] Roles)> Me(string bearer)
{
    var me = await Get("/api/auth/me", bearer);
    if (me.Status != 200) return ("", "", []);
    using var json = JsonDocument.Parse(me.Body);
    return (json.RootElement.GetProperty("id").GetString()!, json.RootElement.GetProperty("email").GetString()!,
        json.RootElement.GetProperty("roles").EnumerateArray().Select(r => r.GetString()!).Order().ToArray());
}

// Holds the next database command of a request (not an activity insert) until the test lets it go.
(Task Reached, TaskCompletionSource Gate) PauseNextCommand()
{
    var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    failures.BeforeNextCommand = async () => { reached.TrySetResult(); await gate.Task.WaitAsync(TimeSpan.FromSeconds(30)); };
    return (reached.Task, gate);
}

async Task<string> NewExternalUser(string provider, string key, string email, string package = "FREE")
{
    var cookie = await ProviderSignIn(provider, key, email);
    var registered = await Post("register", cookie, PackageBody(package));
    if (registered.Token == "") throw new InvalidOperationException($"registration failed: {registered.Status} {registered.Body}");
    return (await Me(registered.Token)).Id;
}

try
{
    await Run("Endpoints: test host", async () =>
    {
        var cookieOptions = api.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<CookieAuthenticationOptions>>().Get("Identity.External");
        Check("the external cookie handler uses the harness clock (expiry tests are meaningful)", ReferenceEquals(cookieOptions.TimeProvider, clock));
        var providers = await Get("/api/auth/external/providers");
        Check("providers: Google and GitHub (fake credentials)", providers.Body == "[\"Google\",\"GitHub\"]", providers.Body);
    });

    await Run("Endpoints: start and the fixed redirect addresses", async () =>
    {
        foreach (var (name, authorize) in new[] { ("google", "https://accounts.google.com/o/oauth2/v2/auth"), ("GitHub", "https://github.com/login/oauth/authorize"), ("GITHUB", "https://github.com/login/oauth/authorize") })
        {
            var start = await Get($"/api/auth/external/{name}/start");
            Check($"start {name}: redirect to the provider's authorize page", start.Status == 302 && start.Location.StartsWith(authorize + "?"), $"{start.Status} {start.Location.Split('?')[0]}");
            Check($"start {name}: not cacheable", start.CacheControl.Contains("no-store"), start.CacheControl);
        }
        foreach (var name in new[] { "facebook", "signin-google", "Identity.External", "Identity.Bearer", "%20Google" })
        {
            var unknown = await Get($"/api/auth/external/{name}/start");
            Check($"start \"{name}\": 404", unknown.Status == 404, unknown.Status.ToString());
        }
        var evil = await Get("/api/auth/external/google/start?returnUrl=http%3A%2F%2Fevil.example&redirect_uri=http%3A%2F%2Fevil.example&RedirectUri=http%3A%2F%2Fevil.example");
        var redirectUri = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(evil.Location).Query)["redirect_uri"].ToString();
        Check("browser-supplied return or callback addresses are ignored: the callback is fixed", redirectUri == $"{http.BaseAddress!.ToString().TrimEnd('/')}/api/auth/external/signin-google", redirectUri);
        var cookie = await ProviderSignIn("Google", NewKey(), NewEmail("redirect"), startQuery: "?returnUrl=http%3A%2F%2Fevil.example");
        Check("after the provider: back to exactly {frontend}/?externalLogin=done, with no code, state or token in the address", cookie.Length > 40);

        var before = await LastActivityId();
        var forged = await Get("/api/auth/external/signin-github?code=forged-code&state=forged-state");
        Check("a failed callback redirects to {frontend}/?externalLogin=failed", forged.Status == 302 && forged.Location == $"{Frontend}/?externalLogin=failed", $"{forged.Status} {forged.Location}");
        Check("a failed callback is logged as auth.external_failed, anonymous, not successful",
            await ActivityAfter(before, "auth.external_failed") == "auth.external_failed|-|Anonymous|false|302|-|-|Provider GitHub; provider sign-in failed");
        await Task.Delay(300);
        Check("exactly one activity row for the failed callback", await Sql($"""SELECT count(*) FROM "ActivityLogs" WHERE "Id" > {before}""") == "1");
    });

    await Run("Endpoints: request checks come before the state is used", async () =>
    {
        var cookie = await ProviderSignIn("Google", NewKey(), NewEmail("checks"));
        var bad = new (string Name, Func<Task<Reply>> Send, int Status)[]
        {
            ("no Origin", () => Post("register", cookie, PackageBody("PRO"), origin: null), 403),
            ("another site's Origin", () => Post("register", cookie, PackageBody("PRO"), origin: "http://evil.example"), 403),
            ("Origin with a trailing slash", () => Post("register", cookie, PackageBody("PRO"), origin: Frontend + "/"), 403),
            ("Content-Type text/plain", () => Post("register", cookie, PackageBody("PRO"), contentType: "text/plain"), 415),
            ("form content type", () => Post("register", cookie, "package=PRO", contentType: "application/x-www-form-urlencoded"), 415),
            ("JSON with charset latin1", () => Post("register", cookie, PackageBody("PRO"), contentType: "application/json; charset=latin1"), 415),
            ("malformed JSON", () => Post("register", cookie, "{\"package\":"), 400),
            ("empty body", () => Post("register", cookie, ""), 400),
            ("JSON null", () => Post("register", cookie, "null"), 400),
            ("JSON array", () => Post("register", cookie, "[]"), 400),
            ("a number as package", () => Post("register", cookie, "{\"package\":5}"), 400),
            ("an email in the body", () => Post("register", cookie, "{\"package\":\"PRO\",\"email\":\"attacker@example.com\"}"), 400),
            ("a user ID in the body", () => Post("link", cookie, "{\"password\":\"Test1234\",\"userId\":\"x\"}"), 400),
            ("a role in the body", () => Post("complete", cookie, "{\"role\":\"Admin\"}"), 400),
            ("trailing data after the object", () => Post("register", cookie, "{\"package\":\"PRO\"}{}"), 400),
            ("a body over 4 KB", () => Post("link", cookie, Password(new string('a', 5000))), 400),
            ("a chunked body over 4 KB (no Content-Length: the limit applies while reading)", () => Post("link", cookie, Password(new string('b', 5000)), chunked: true), 400),
            ("a chunked malformed body", () => Post("register", cookie, "{\"package\":", chunked: true), 400),
            ("a chunked empty body", () => Post("register", cookie, "", chunked: true), 400),
        };
        foreach (var (name, send, status) in bad)
        {
            var reply = await send();
            Check($"{name}: {status} invalidRequest, the cookie is left alone", reply.Status == status && reply.Json("status") == "invalidRequest" && reply.ExternalCookie == "", $"{reply.Status} {reply.Body} {reply.ExternalCookie}");
        }
        var after = await Post("complete", cookie, "{}");
        Check("after all refused requests the sign-in still works (nothing was reserved or used): registrationRequired",
            after.Status == 200 && after.Json("status") == "registrationRequired" && after.ExternalCookie == "", $"{after.Status} {after.Body}");
        Check("no account was created by any refused request", await Sql($"""SELECT count(*) FROM "AspNetUsers" WHERE "Email" = 'attacker@example.com'""") == "0");
        var chunkedValid = await Post("complete", cookie, "{}", chunked: true);
        Check("a valid chunked body (no Content-Length) is read normally: registrationRequired", chunkedValid.Status == 200 && chunkedValid.Json("status") == "registrationRequired", $"{chunkedValid.Status} {chunkedValid.Body}");

        // Safeguard B: a property given twice is refused, before anything is reserved.
        Reply? chunkedDuplicate = null;
        var duplicateEmail = NewEmail("duplicate");
        var duplicateCookie = await ProviderSignIn("GitHub", NewKey(), duplicateEmail);
        var duplicateStatesBefore = states.Count;
        foreach (var (endpoint, name, json) in new[]
        {
            ("register", "identical values", "{\"package\":\"PRO\",\"package\":\"PRO\"}"),
            ("register", "different values", "{\"package\":\"FREE\",\"package\":\"GOLD\"}"),
            ("register", "valid then invalid", "{\"package\":\"PRO\",\"package\":\"PLATINUM\"}"),
            ("register", "invalid then valid", "{\"package\":\"PLATINUM\",\"package\":\"PRO\"}"),
            ("register", "different letter case", "{\"package\":\"PRO\",\"Package\":\"PRO\"}"),
            ("register", "upper case first", "{\"PACKAGE\":\"GOLD\",\"package\":\"FREE\"}"),
            ("register", "null then valid", "{\"package\":null,\"package\":\"PRO\"}"),
            ("register", "valid then a wrong type", "{\"package\":\"PRO\",\"package\":5}"),
            ("link", "identical passwords", "{\"password\":\"Test1234\",\"password\":\"Test1234\"}"),
            ("link", "different passwords", "{\"password\":\"Wrong1234\",\"password\":\"Test1234\"}"),
            ("link", "valid then empty", "{\"password\":\"Test1234\",\"password\":\"\"}"),
            ("link", "empty then valid", "{\"password\":\"\",\"password\":\"Test1234\"}"),
            ("link", "different letter case", "{\"Password\":\"Test1234\",\"password\":\"Test1234\"}"),
            ("complete", "an unknown property twice", "{\"x\":1,\"x\":1}"),
        })
        {
            var reply = await Post(endpoint, duplicateCookie, json);
            Check($"duplicate property, {endpoint}, {name}: 400 invalidRequest, cookie left alone, no token",
                reply.Status == 400 && reply.Json("status") == "invalidRequest" && reply.ExternalCookie == "" && reply.Token == "", $"{reply.Status} {reply.Body}");
            chunkedDuplicate ??= reply;
        }
        var chunkedDup = await Post("register", duplicateCookie, "{\"package\":\"FREE\",\"package\":\"GOLD\"}", chunked: true);
        Check("duplicate property in a chunked body (no Content-Length): 400 invalidRequest", chunkedDup.Status == 400 && chunkedDup.Json("status") == "invalidRequest", chunkedDup.Body);
        Check("no account and no new state after the refused duplicates", await UserCount(duplicateEmail) == "0" && states.Count == duplicateStatesBefore);
        var afterDuplicates = await Post("register", duplicateCookie, PackageBody("PRO"));
        Check("the same sign-in is still usable afterwards (nothing was reserved or used): a valid body registers with PRO",
            afterDuplicates.Status == 200 && afterDuplicates.Token != "" && await Sql($"""SELECT "CurrentPackage" FROM "AspNetUsers" WHERE "Email" = '{duplicateEmail}'""") == "PRO", $"{afterDuplicates.Status} {afterDuplicates.Body}");

        foreach (var (name, header) in new[] { ("no external cookie", ""), ("a forged external cookie", "PhotoApp.External=CfDJ8forged-not-a-real-ticket"), ("an application bearer cookie name", "Identity.Bearer=x") })
        {
            var reply = await Post("complete", header, "{}");
            Check($"{name}: 401 signInExpired and the cookie is deleted", reply.Status == 401 && reply.Json("status") == "signInExpired" && reply.Cleared, $"{reply.Status} {reply.Body} {reply.ExternalCookie}");
        }
        foreach (var url in new[] { "/api/auth/me", "/api/admin/users", "/harness/claims" })
        {
            Check($"the external cookie does not authorize {url}", (await Get(url, cookie: cookie)).Status == 401);
        }
    });

    await Run("Endpoints: new users register with FREE, PRO or GOLD", async () =>
    {
        foreach (var (package, provider) in new[] { ("FREE", "Google"), ("PRO", "GitHub"), ("GOLD", "Google") })
        {
            var key = NewKey();
            var email = NewEmail($"http-{package.ToLowerInvariant()}");
            var cookie = await ProviderSignIn(provider, key, email);
            var before = await LastActivityId();
            var complete = await Post("complete", cookie, "{}");
            Check($"{package}: complete says registrationRequired (200), the cookie stays", complete.Status == 200 && complete.Json("status") == "registrationRequired" && complete.ExternalCookie == "", $"{complete.Status} {complete.Body}");
            Check($"{package}: that intermediate answer is NOT logged as a successful login",
                await ActivityAfter(before, "auth.external_login") == $"auth.external_login|-|Anonymous|false|200|-|-|Provider {provider}; registration required, not signed in");
            var invalid = await Post("register", cookie, PackageBody("PLATINUM"));
            Check($"{package}: an unknown package is 400 invalidPackage, the cookie stays", invalid.Status == 400 && invalid.Json("status") == "invalidPackage" && invalid.ExternalCookie == "", $"{invalid.Status} {invalid.Body}");
            var missing = await Post("register", cookie, "{}");
            Check($"{package}: no package is 400 invalidPackage (no silent FREE)", missing.Status == 400 && missing.Json("status") == "invalidPackage");
            before = await LastActivityId();
            var registered = await Post("register", cookie, PackageBody(package));
            Check($"{package}: the retry registers and returns a bearer token in the /login format",
                registered.Status == 200 && registered.Json("tokenType") == "Bearer" && registered.Token.Length > 40 && registered.Json("refreshToken").Length > 40, $"{registered.Status} {registered.Body}");
            Check($"{package}: the external cookie is deleted in the same answer", registered.Cleared, registered.ExternalCookie);
            Check($"{package}: the token answer has Cache-Control: no-store", registered.CacheControl.Contains("no-store"), registered.CacheControl);
            var (id, meEmail, roles) = await Me(registered.Token);
            Check($"{package}: the token authenticates /api/auth/me as the new user, role User only", id != "" && meEmail == email && roles.SequenceEqual(["User"]), $"{id} {meEmail} {string.Join(",", roles)}");
            Check($"{package}: the account row: package, confirmed email, no password, user name = email",
                await Sql($"""SELECT "CurrentPackage" || '|' || "EmailConfirmed"::text || '|' || ("PasswordHash" IS NULL)::text || '|' || ("UserName" = "Email")::text FROM "AspNetUsers" WHERE "Id" = '{id}'""") == $"{package}|true|true|true");
            Check($"{package}: one external login for {provider}", await Logins(id) == $"{provider}:{key}:{provider}", await Logins(id));
            Check($"{package}: the registration is logged for that user, as its target",
                await ActivityAfter(before, "auth.external_register") == $"auth.external_register|{id}|User|true|200|User|{id}|Provider {provider}; registered with package {package}");
            Check($"{package}: exactly one auth.external_* activity row for that one request",
                await Sql($"""SELECT count(*) FROM "ActivityLogs" WHERE "Id" > {before} AND "Action" LIKE 'auth.external%'""") == "1");
            Check($"{package}: a normal user's token gets 403 on an admin endpoint", (await Get("/api/admin/users", registered.Token)).Status == 403);
            var replay = await Post("register", cookie, PackageBody(package));
            Check($"{package}: replaying the used cookie: 401 signInExpired, cookie deleted, no second account",
                replay.Status == 401 && replay.Json("status") == "signInExpired" && replay.Cleared && await UserCount(email) == "1", $"{replay.Status} {replay.Body}");

            var changed = provider == "GitHub" ? null : NewEmail("changed-at-provider");
            var returning = await ProviderSignIn(provider, key, changed);
            before = await LastActivityId();
            var login = await Post("complete", returning, "{}");
            Check($"{package}: returning user (provider email {(changed is null ? "missing" : "changed")}): complete returns a token for the same account",
                login.Status == 200 && login.Token != "" && (await Me(login.Token)).Id == id && login.Cleared, $"{login.Status} {login.Body}");
            Check($"{package}: the returning login is logged as a successful auth.external_login by that user",
                await ActivityAfter(before, "auth.external_login") == $"auth.external_login|{id}|User|true|200|-|-|Provider {provider}; signed in");
            Check($"{package}: the PhotoApp email did not follow the provider", await Sql($"""SELECT "Email" FROM "AspNetUsers" WHERE "Id" = '{id}'""") == email);
        }
    });

    await Run("Endpoints: bearer principal is the PhotoApp user, never the provider identity", async () =>
    {
        var cookie = await ProviderSignIn("GitHub", NewKey(), NewEmail("claims"));
        var registered = await Post("register", cookie, PackageBody("FREE"));
        var claims = await Get("/harness/claims", registered.Token);
        using var json = JsonDocument.Parse(claims.Body);
        var types = json.RootElement.GetProperty("types").EnumerateArray().Select(t => t.GetString()!).ToArray();
        var roles = json.RootElement.GetProperty("roles").EnumerateArray().Select(t => t.GetString()!).ToArray();
        Check("the bearer principal has the Identity claims (NameIdentifier, Name, Role)",
            types.Contains(ClaimTypes.NameIdentifier) && types.Contains(ClaimTypes.Name) && types.Contains(ClaimTypes.Role), string.Join(",", types));
        Check("no photoapp:external:* claim and no provider claim in the bearer principal", !types.Any(t => t.StartsWith("photoapp:external:") || t.Contains("urn:")), string.Join(",", types));
        Check("roles come from the Identity role store: User only", roles.SequenceEqual(["User"]), string.Join(",", roles));
    });

    await Run("Endpoints: an existing password account is linked only with its password", async () =>
    {
        var email = NewEmail("http-local");
        var id = await LocalUser(email, "GOLD");
        await Sql($"""UPDATE "AspNetUsers" SET "PendingPackage" = 'PRO', "PendingPackageEffectiveAtUtc" = '2027-01-01 00:00:00' WHERE "Id" = '{id}'""");
        var rowBefore = await Row(id);
        var key = NewKey();
        var cookie = await ProviderSignIn("Google", key, email);
        var complete = await Post("complete", cookie, "{}");
        Check("complete: 200 linkRequired, not signed in, cookie stays", complete.Status == 200 && complete.Json("status") == "linkRequired" && complete.Token == "" && complete.ExternalCookie == "", complete.Body);
        var register = await Post("register", cookie, PackageBody("FREE"));
        Check("register instead: 200 linkRequired, no second account", register.Status == 200 && register.Json("status") == "linkRequired" && await UserCount(email) == "1", register.Body);
        var before = await LastActivityId();
        var wrong = await Post("link", cookie, Password("WrongPass1"));
        Check("wrong password: 400 wrongPassword, cookie stays, no login", wrong.Status == 400 && wrong.Json("status") == "wrongPassword" && wrong.ExternalCookie == "" && await Logins(id) == "", wrong.Body);
        Check("the wrong password is logged as an unsuccessful auth.external_link (anonymous)",
            await ActivityAfter(before, "auth.external_link") == "auth.external_link|-|Anonymous|false|400|-|-|Provider Google; wrongPassword");
        var empty = await Post("link", cookie, "{}");
        Check("no password: 400 wrongPassword", empty.Status == 400 && empty.Json("status") == "wrongPassword");
        before = await LastActivityId();
        var linked = await Post("link", cookie, Password("Test1234"));
        Check("the correct password on retry: 200 bearer token, cookie deleted", linked.Status == 200 && linked.Token != "" && linked.Cleared, $"{linked.Status} {linked.Body}");
        var me = await Me(linked.Token);
        Check("the token belongs to the existing account; roles unchanged (User)", me.Id == id && me.Roles.SequenceEqual(["User"]), $"{me.Id} {string.Join(",", me.Roles)}");
        Check("email, package and pending package unchanged; failed-attempt counter reset",
            (await Row(id)).Split('|')[..9].SequenceEqual(rowBefore.Split('|')[..9]) && (await Row(id)).Split('|')[9] == "0", $"{rowBefore} -> {await Row(id)}");
        Check("the link is logged as a successful auth.external_link by that user, as its target",
            await ActivityAfter(before, "auth.external_link") == $"auth.external_link|{id}|User|true|200|User|{id}|Provider Google; linked to the existing account");
        var again = await Post("complete", await ProviderSignIn("Google", key, email), "{}");
        Check("next time the provider signs in directly", again.Status == 200 && (await Me(again.Token)).Id == id);
    });

    await Run("Endpoints: lockout while linking", async () =>
    {
        var email = NewEmail("http-lockout");
        var id = await LocalUser(email);
        var cookie = await ProviderSignIn("GitHub", NewKey(), email);
        var statuses = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var r = await Post("link", cookie, Password($"WrongPass{i}"));
            statuses.Add($"{r.Status}:{r.Json("status")}");
        }
        Check("four wrong passwords are retryable (400 wrongPassword), the fifth locks: 403 lockedOut",
            statuses.Take(4).All(s => s == "400:wrongPassword") && statuses[4] == "403:lockedOut", string.Join(" ", statuses));
        var after = await Post("link", cookie, Password("Test1234"));
        Check("the lockout ended this sign-in: the cookie no longer works (401)", after.Status == 401 && after.Cleared, after.Body);
        var fresh = await Post("link", await ProviderSignIn("GitHub", NewKey(), email), Password("Test1234"));
        Check("a new provider sign-in with the correct password is still locked out (403), nothing linked", fresh.Status == 403 && fresh.Json("status") == "lockedOut" && await Logins(id) == "", fresh.Body);
    });

    await Run("Endpoints: refused emails and the passwordless collision", async () =>
    {
        var shared = NewEmail("http-passwordless");
        var ownerId = await NewExternalUser("Google", NewKey(), shared);
        var collision = await ProviderSignIn("GitHub", NewKey(), shared);
        var cf = await Post("complete", collision, "{}");
        Check("another provider with the same email as a passwordless account: 409 useOtherProvider, cookie deleted",
            cf.Status == 409 && cf.Json("status") == "useOtherProvider" && cf.Cleared, cf.Body);
        Check("and that sign-in is over (replay 401)", (await Post("link", collision, Password("Test1234"))).Status == 401);
        Check("the passwordless account keeps only its Google login", (await Logins(ownerId)).StartsWith("Google:") && !(await Logins(ownerId)).Contains("GitHub"));

        foreach (var (name, provider, email, verified, status) in new[]
        {
            ("unverified email", "Google", (string?)NewEmail("http-unverified"), false, "emailNotVerified"),
            ("GitHub noreply email", "GitHub", (string?)$"{Random.Shared.Next(1000, 9999)}+octo-{run}@users.noreply.github.com", true, "emailNotAllowed"),
            ("no email", "GitHub", (string?)null, true, "emailUnavailable"),
        })
        {
            foreach (var endpoint in new[] { "complete", "register", "link" })
            {
                var cookie = await ProviderSignIn(provider, NewKey(), email, verified);
                var reply = await Post(endpoint, cookie, endpoint == "register" ? PackageBody("PRO") : endpoint == "link" ? Password("Test1234") : "{}");
                Check($"{name}, {endpoint}: 403 {status}, cookie deleted, no account", reply.Status == 403 && reply.Json("status") == status && reply.Cleared
                    && (email is null || await UserCount(email) == "0"), $"{reply.Status} {reply.Body}");
            }
        }
    });

    await Run("Endpoints: an administrator's email change during linking (AccountChanged)", async () =>
    {
        var email = NewEmail("http-adminrace");
        var id = await LocalUser(email, "PRO");
        var newEmail = NewEmail("http-adminrace-new");
        var cookie = await ProviderSignIn("Google", NewKey(), email);
        failures.BeforeFirstLock = async () =>
        {
            await using var scope = provider.CreateAsyncScope();
            var sp = scope.ServiceProvider;
            var command = new PhotoApp.Api.Admin.Commands.UpdateUserCommand(id, new PhotoApp.Api.DTOs.AdminUpdateUserRequest { Email = newEmail },
                sp.GetRequiredService<UserManager<ApplicationUser>>(), sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<SubscriptionService>());
            if (!(await command.ExecuteAsync()).Succeeded) throw new InvalidOperationException("admin email change failed in the test");
        };
        var reply = await Post("link", cookie, Password("Test1234"));
        var hookRan = failures.BeforeFirstLock is null;
        failures.BeforeFirstLock = null;
        Check("the admin change happened between the lookup and the row lock", hookRan && (await Row(id)).StartsWith($"{newEmail}|"));
        Check("409 accountChanged, cookie deleted, no token", reply.Status == 409 && reply.Json("status") == "accountChanged" && reply.Cleared && reply.Token == "", $"{reply.Status} {reply.Body}");
        Check("no external login was attached", await Logins(id) == "");
        Check("the terminal answer ended the sign-in for good: the same cookie gets 401", (await Post("link", cookie, Password("Test1234"))).Status == 401);
    });

    await Run("Endpoints: an administrator links a provider and keeps exactly its roles", async () =>
    {
        var email = NewEmail("http-admin");
        var id = await LocalUser(email, "GOLD", admin: true);
        var cookie = await ProviderSignIn("GitHub", NewKey(), email);
        var before = await LastActivityId();
        var linked = await Post("link", cookie, Password("Test1234"));
        var me = await Me(linked.Token);
        Check("linked; the token's roles are Admin and User from the role store", linked.Status == 200 && me.Id == id && me.Roles.SequenceEqual(["Admin", "User"]), $"{linked.Status} {string.Join(",", me.Roles)}");
        Check("the token works on a real admin endpoint (200)", (await Get("/api/admin/users", linked.Token)).Status == 200);
        Check("roles in the database unchanged", await Roles(id) == "Admin,User");
        Check("the link is logged with actor role Admin", (await ActivityAfter(before, "auth.external_link")).StartsWith($"auth.external_link|{id}|Admin|true|200|"));
        foreach (var action in new[] { "auth.external_register", "auth.external_login", "auth.external_failed" })
        {
            var filtered = await Get($"/api/admin/activities?action={action}", linked.Token);
            using var json = JsonDocument.Parse(filtered.Body);
            var items = json.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("action").GetString()).ToList();
            Check($"the admin activity filter for {action} returns only that action", filtered.Status == 200 && items.Count > 0 && items.All(a => a == action), $"{filtered.Status} {items.Count}");
        }
        var stats = await Get($"/api/admin/users/{id}/statistics", linked.Token);
        Check("admin statistics still work for an account with an external login (200)", stats.Status == 200, stats.Status.ToString());
    });

    await Run("Endpoints: the token matches the local login, the principal only has application claims", async () =>
    {
        var localEmail = NewEmail("format-local");
        await LocalUser(localEmail);
        var localRequest = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login") { Content = new StringContent(JsonSerializer.Serialize(new { email = localEmail, password = "Test1234" })) };
        localRequest.Content.Headers.ContentType = new("application/json");
        var local = await Send(localRequest);
        var cookie = await ProviderSignIn("Google", NewKey(), NewEmail("format-external"));
        var external = await Post("register", cookie, PackageBody("FREE"));
        string Shape(Reply r)
        {
            using var json = JsonDocument.Parse(r.Body);
            return string.Join(",", json.RootElement.EnumerateObject().Select(p => $"{p.Name}:{p.Value.ValueKind}").Order()) + "|" + json.RootElement.GetProperty("expiresIn").GetRawText();
        }
        Check("the external token answer has exactly the fields, types and lifetime of POST /api/auth/login", local.Status == 200 && external.Status == 200 && Shape(local) == Shape(external), $"{Shape(local)} vs {Shape(external)}");
        async Task<string[]> Types(string token)
        {
            using var json = JsonDocument.Parse((await Get("/harness/claims", token)).Body);
            return json.RootElement.GetProperty("types").EnumerateArray().Select(t => t.GetString()!).ToArray();
        }
        var localTypes = await Types(local.Token);
        var externalTypes = await Types(external.Token);
        Check("the external principal has the same claim types as a password login, minus the password method claim (amr)",
            externalTypes.SequenceEqual(localTypes.Where(t => t != "amr")), $"{string.Join(",", localTypes)} vs {string.Join(",", externalTypes)}");
        var allowed = new[] { ClaimTypes.NameIdentifier, ClaimTypes.Name, ClaimTypes.Email, ClaimTypes.Role, "AspNet.Identity.SecurityStamp" };
        Check("only application identity and authorization claim types", externalTypes.All(allowed.Contains), string.Join(",", externalTypes));
    });

    await Run("Safeguard A: a new sign-in, a replaced cookie, a failed or cancelled callback end the previous sign-in", async () =>
    {
        async Task<bool> CopyIsDead(string copy)
        {
            var answers = new[] { await Post("complete", copy, "{}"), await Post("register", copy, PackageBody("PRO")), await Post("link", copy, Password("Test1234")) };
            return answers.All(r => r.Status == 401 && r.Json("status") == "signInExpired" && r.Token == "");
        }

        // 1. A new sign-in starts while the browser has a valid external cookie.
        var first = await ProviderSignIn("Google", NewKey(), NewEmail("replaced-at-start"));
        var before = await LastActivityId();
        var (state, cookies) = await Start("GitHub", existingCookie: first);
        Check("start with an existing external cookie: the start answer deletes that cookie", lastStart.External.StartsWith("PhotoApp.External=;") && lastStart.External.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase), lastStart.External);
        Check("start sets an HttpOnly, SameSite=Lax attempt cookie limited to the external sign-in paths",
            lastStart.Attempt.Contains("httponly", StringComparison.OrdinalIgnoreCase) && lastStart.Attempt.Contains("samesite=lax", StringComparison.OrdinalIgnoreCase)
            && lastStart.Attempt.Contains("path=/api/auth/external", StringComparison.OrdinalIgnoreCase), lastStart.Attempt);
        var copyAnswer = await Post("complete", first, "{}");
        Check("a captured copy of the earlier cookie: 401 signInExpired, no token", copyAnswer.Status == 401 && copyAnswer.Json("status") == "signInExpired" && copyAnswer.Token == "", copyAnswer.Body);
        Check("and that answer does not touch the browser's cookie (it belongs to the newer sign-in now)", copyAnswer.ExternalCookie == "", copyAnswer.ExternalCookie);
        Check("the refusal is logged with the reason", (await ActivityAfter(before, "auth.external_login")).EndsWith("Provider Google; sign-in was replaced by a newer one"));
        Check("the copy cannot start any operation (complete, register, link)", await CopyIsDead(first));

        // 2. The callback itself replaces an existing cookie (the start did not see it).
        var older = await ProviderSignIn("GitHub", NewKey(), NewEmail("replaced-at-callback"));
        var newer = await ProviderSignIn("Google", NewKey(), NewEmail("replacing"), existingCookie: older, existingAtStart: false);
        Check("a successful callback replaces the existing cookie with a new one", newer != older && newer.Length > 40);
        var newerWorks = await Post("complete", newer, "{}");
        Check("the new cookie works", newerWorks.Status == 200 && newerWorks.Json("status") == "registrationRequired", newerWorks.Body);
        Check("the replaced cookie's copy is dead", await CopyIsDead(older));

        // 3. A failed callback of the current attempt.
        var beforeFailure = await ProviderSignIn("Google", NewKey(), NewEmail("before-failure"));
        var (failState, failCookies) = await Start("Google");
        fake.AnswerError("https://oauth2.googleapis.com/token", HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\"}");
        var failed = await Callback("Google", $"code=harness-fake-code-{Guid.NewGuid():N}&state={Uri.EscapeDataString(failState)}", $"{failCookies}; {beforeFailure}");
        Check("a failed callback: externalLogin=failed and the existing external cookie is deleted", failed.Location == $"{Frontend}/?externalLogin=failed" && failed.Cleared, $"{failed.Location} {failed.ExternalCookie}");
        Check("the failed callback ended its attempt (attempt cookie deleted)", AttemptCookieDeleted(failed.AttemptCookie), failed.AttemptCookie);
        Check("the copy of the cookie from before the failed callback is dead", await CopyIsDead(beforeFailure));

        // 4. A cancelled callback of the current attempt.
        var beforeCancel = await ProviderSignIn("GitHub", NewKey(), NewEmail("before-cancel"));
        var (cancelState, cancelCookies) = await Start("GitHub");
        var cancelled = await Callback("GitHub", $"error=access_denied&state={Uri.EscapeDataString(cancelState)}", $"{cancelCookies}; {beforeCancel}");
        Check("a cancelled callback: externalLogin=cancelled and the existing external cookie is deleted", cancelled.Location == $"{Frontend}/?externalLogin=cancelled" && cancelled.Cleared, $"{cancelled.Location} {cancelled.ExternalCookie}");
        Check("the cancelled callback ended its attempt (attempt cookie deleted)", AttemptCookieDeleted(cancelled.AttemptCookie), cancelled.AttemptCookie);
        Check("the copy of the cookie from before the cancellation is dead", await CopyIsDead(beforeCancel));
    });

    await Run("Safeguard A: invalidation racing with a request that holds the state", async () =>
    {
        // Invalidation wins before Complete: the database change commits, no token is issued.
        var key = NewKey();
        var email = NewEmail("invalidated-in-progress");
        var held = await ProviderSignIn("GitHub", key, email);
        var before = await LastActivityId();
        var (reached, gate) = PauseNextCommand();
        var register = Post("register", held, PackageBody("GOLD"));
        await reached.WaitAsync(TimeSpan.FromSeconds(10));
        var busy = await Post("complete", held, "{}");
        Check("while the request holds the state, another request gets 409 inProgress", busy.Status == 409 && busy.Json("status") == "inProgress");
        var replacement = await ProviderSignIn("Google", NewKey(), NewEmail("replacement"), existingCookie: held);
        gate.SetResult();
        var heldAnswer = await register;
        Check("invalidation won before Complete: 401 signInExpired, NO bearer token", heldAnswer.Status == 401 && heldAnswer.Json("status") == "signInExpired" && heldAnswer.Token == "" && !heldAnswer.Body.Contains("accessToken"), $"{heldAnswer.Status} {heldAnswer.Body}");
        Check("the losing request does not delete the browser's (newer) cookie", heldAnswer.ExternalCookie == "", heldAnswer.ExternalCookie);
        Check("logged as not successful, with the reason", (await ActivityAfter(before, "auth.external_register")).EndsWith("Provider GitHub; registered, but the sign-in was replaced before completion; no token issued"));
        Check("the committed account stays (documented: no atomicity across database and state store)", await UserCount(email) == "1");
        var replacementWorks = await Post("complete", replacement, "{}");
        Check("the newer sign-in is unaffected", replacementWorks.Status == 200 && replacementWorks.Json("status") == "registrationRequired", replacementWorks.Body);
        var recovered = await Post("complete", await ProviderSignIn("GitHub", key, email), "{}");
        Check("recovery: a new provider sign-in finds the committed account and gets a token", recovered.Status == 200 && recovered.Token != "" && (await Me(recovered.Token)).Email == email, recovered.Body);

        // Invalidation wins before Release: the retry with that cookie is impossible.
        var retryable = await ProviderSignIn("Google", NewKey(), NewEmail("invalidated-before-release"));
        var (reached2, gate2) = PauseNextCommand();
        var complete = Post("complete", retryable, "{}");
        await reached2.WaitAsync(TimeSpan.FromSeconds(10));
        await ProviderSignIn("GitHub", NewKey(), NewEmail("replacement-2"), existingCookie: retryable);
        gate2.SetResult();
        var released = await complete;
        Check("invalidation won before Release: 401 signInExpired instead of registrationRequired, cookie left alone",
            released.Status == 401 && released.Json("status") == "signInExpired" && released.ExternalCookie == "", $"{released.Status} {released.Body}");
        Check("that cookie stays dead", (await Post("register", retryable, PackageBody("PRO"))).Status == 401);

        // Release before invalidation: the released state is invalidated by the next start.
        var releasedFirst = await ProviderSignIn("GitHub", NewKey(), NewEmail("released-first"));
        Check("released first (registrationRequired)", (await Post("complete", releasedFirst, "{}")).Json("status") == "registrationRequired");
        await Start("Google", existingCookie: releasedFirst);
        Check("then a new start invalidates it: its copy gets 401", (await Post("register", releasedFirst, PackageBody("PRO"))).Status == 401);

        // Complete before invalidation: the token was issued; invalidation cannot recall it and changes nothing.
        var completedFirst = await ProviderSignIn("Google", NewKey(), NewEmail("completed-first"));
        var token = await Post("register", completedFirst, PackageBody("FREE"));
        await Start("GitHub", existingCookie: completedFirst);
        Check("complete before invalidation: the token issued before stays valid (a token cannot be called back)", token.Token != "" && (await Get("/api/auth/me", token.Token)).Status == 200);
    });

    await Run("Safeguard A: stale callbacks and overlapping attempts cannot end a newer sign-in", async () =>
    {
        var keyX = NewKey();
        var keyY = NewKey();
        fake.Answer("https://github.com/login/oauth/access_token", $$"""{"access_token":"{{FakeAccessToken}}","token_type":"Bearer"}""");
        fake.Answer(GitHubIdentityAdapter.UserEndpoint, JsonSerializer.Serialize(new { id = long.Parse(keyY), login = "harness-octocat" }));
        fake.Answer(GitHubIdentityAdapter.EmailsEndpoint, JsonSerializer.Serialize(new[] { new { email = NewEmail("overlap"), primary = true, verified = true } }));
        var (stateX, cookiesX) = await Start("GitHub");
        var (stateY, cookiesY) = await Start("GitHub");
        var attemptY = cookiesY.Split("; ")[1];
        var correlationX = cookiesX.Split("; ")[0];
        var correlationY = cookiesY.Split("; ")[0];
        var codeX = $"harness-fake-code-{Guid.NewGuid():N}";
        var codeY = $"harness-fake-code-{Guid.NewGuid():N}";
        Secret(codeX, "authorization code"); Secret(codeY, "authorization code");

        var beforeStale = states.Count;
        var staleX = await Callback("GitHub", $"code={codeX}&state={Uri.EscapeDataString(stateX)}", $"{correlationX}; {attemptY}");
        Check("the callback of an older attempt (the browser has started another): externalLogin=failed, no cookie set or deleted, no state",
            staleX.Location == $"{Frontend}/?externalLogin=failed" && staleX.ExternalCookie == "" && states.Count == beforeStale, $"{staleX.Location} {staleX.ExternalCookie}");
        Check("and it does not end the current attempt (attempt cookie untouched)", staleX.AttemptCookie == "", staleX.AttemptCookie);
        var y = await Callback("GitHub", $"code={codeY}&state={Uri.EscapeDataString(stateY)}", $"{correlationY}; {attemptY}");
        var cookieY = y.ExternalCookie.Split(';')[0];
        Check("the current attempt's callback still succeeds", y.Location == $"{Frontend}/?externalLogin=done" && cookieY.Length > 40, $"{y.Location}");
        Check("a successful callback ends its attempt (attempt cookie deleted): it cannot be used for a second callback", AttemptCookieDeleted(y.AttemptCookie), y.AttemptCookie);
        Secret(cookieY.Split('=', 2).ElementAtOrDefault(1), "external cookie");

        // After Y: the browser has Y's cookie and no attempt cookie (the successful callback deleted it).
        var lateX = await Callback("GitHub", $"code={codeX}&state={Uri.EscapeDataString(stateX)}", $"{correlationX}; {cookieY}");
        Check("a late callback of the older attempt: failed, and the newer sign-in's cookie is left alone", lateX.Location == $"{Frontend}/?externalLogin=failed" && lateX.ExternalCookie == "", lateX.ExternalCookie);
        var replayY = await Callback("GitHub", $"code={codeY}&state={Uri.EscapeDataString(stateY)}", $"{correlationY}; {cookieY}");
        Check("a replay of the finished callback: failed, cookie left alone", replayY.Location == $"{Frontend}/?externalLogin=failed" && replayY.ExternalCookie == "", replayY.ExternalCookie);
        var forged = await Callback("GitHub", "code=forged&state=forged", cookieY);
        Check("a forged callback: failed, the newer cookie is left alone", forged.Location == $"{Frontend}/?externalLogin=failed" && forged.ExternalCookie == "" && forged.AttemptCookie == "", $"{forged.Location} {forged.ExternalCookie}");
        var forgedCancel = await Callback("GitHub", $"error=access_denied&state={Uri.EscapeDataString(stateX)}", $"{correlationX}; {cookieY}");
        Check("a stale cancellation: the redirect is externalLogin=cancelled", forgedCancel.Location == $"{Frontend}/?externalLogin=cancelled", forgedCancel.Location);
        Check("a stale cancellation: the newer browser cookie is untouched (not deleted, not replaced)", forgedCancel.ExternalCookie == "" && forgedCancel.AttemptCookie == "", forgedCancel.ExternalCookie);
        var afterStaleCancel = await Post("complete", cookieY, "{}");
        Check("a stale cancellation: the newer state is still valid and usable", afterStaleCancel.Status == 200 && afterStaleCancel.Json("status") == "registrationRequired", afterStaleCancel.Body);
        var otherAttempt = (await Start("GitHub")).Correlation.Split("; ")[1];
        var wrongAttempt = await Callback("GitHub", $"code={codeY}&state={Uri.EscapeDataString(stateY)}", $"{correlationY}; {otherAttempt}; {cookieY}");
        Check("a callback with another attempt's cookie: failed, cookie left alone", wrongAttempt.Location == $"{Frontend}/?externalLogin=failed" && wrongAttempt.ExternalCookie == "", wrongAttempt.ExternalCookie);
        var stillY = await Post("complete", cookieY, "{}");
        Check("after all stale callbacks the newer sign-in still works", stillY.Status == 200 && stillY.Json("status") == "registrationRequired", stillY.Body);

        // Other browsers are never affected.
        var browserA = await ProviderSignIn("Google", NewKey(), NewEmail("browser-a"));
        var browserB = await ProviderSignIn("GitHub", NewKey(), NewEmail("browser-b"));
        await ProviderSignIn("Google", NewKey(), NewEmail("browser-a-again"), existingCookie: browserA);
        await Callback("Google", "code=forged&state=forged", browserA);
        var bWorks = await Post("complete", browserB, "{}");
        Check("another browser's sign-in is not invalidated by this browser's new sign-in or failures", bWorks.Status == 200 && bWorks.Json("status") == "registrationRequired", bWorks.Body);
    });

    await Run("Endpoints: real library errors with sensitive data do not reach logs or answers", async () =>
    {
        // A real PostgreSQL error (not-null violation) whose row data contains this registration's email and provider
        // key. The statement builds them with reverse(), so they appear only in PostgreSQL's error DETAIL, never in SQL text.
        var key = NewKey();
        var email = NewEmail("pg-detail");
        var cookie = await ProviderSignIn("GitHub", key, email);
        string Reverse(string text) => new string(text.Reverse().ToArray());
        failures.PostgresErrorSql = $"""INSERT INTO "AspNetUserLogins" ("LoginProvider", "ProviderKey", "ProviderDisplayName") VALUES ('GitHub', reverse('{Reverse(key)}'), reverse('{Reverse(email)}'))""";
        var failed = await Post("register", cookie, PackageBody("PRO"));
        failures.PostgresErrorSql = null;
        Check("500 error, cookie deleted, no account (rollback)", failed.Status == 500 && failed.Json("status") == "error" && failed.Cleared && await UserCount(email) == "0", $"{failed.Status} {failed.Body}");
        var pgLogs = allLevels.Messages.Where(m => m.Contains("23502")).ToList();
        Check("the real PostgreSQL error is logged with its error code (SqlState 23502)", pgLogs.Any(m => m.Contains("External sign-in failed unexpectedly") && m.Contains("SqlState 23502")));
        Check("its row data (email, provider key) is in no log entry at any level, nor in the answer",
            !allLevels.Messages.Any(m => m.Contains(email) && m.Contains("23502")) && !allLevels.Messages.Any(m => m.Contains(key)) && !failed.Body.Contains(email), pgLogs.FirstOrDefault()?[..Math.Min(300, pgLogs.First().Length)] ?? "");
        Check("no PostgreSQL exception message is logged during the sign-in request (only types and the code)", !allLevels.Messages.Any(m => m.Contains("null value in column")));

        // Synthetic exceptions with sensitive text: inside the service (caught by the controller) and escaping to the
        // exception handler.
        var syntheticOuter = $"synthetic-exception-secret-{run}";
        var syntheticInner = $"synthetic-inner-secret-{run}";
        Secret(syntheticOuter, "synthetic exception text"); Secret(syntheticInner, "synthetic exception text");
        foreach (var value in throwSecrets) Secret(value, "synthetic exception text");
        failures.FailWith = new InvalidOperationException(syntheticOuter, new HttpRequestException(syntheticInner));
        failures.FailInsertInto = "AspNetUserLogins";
        var syntheticFailure = await Post("register", await ProviderSignIn("Google", NewKey(), NewEmail("synthetic")), PackageBody("PRO"));
        failures.FailInsertInto = null; failures.FailWith = null;
        Check("a synthetic exception with sensitive text: 500 {\"status\":\"error\"} only", syntheticFailure.Status == 500 && syntheticFailure.Body == "{\"status\":\"error\"}", syntheticFailure.Body);
        Check("its type chain is logged", logs.Messages.Any(m => m.Contains("System.InvalidOperationException <- System.Net.Http.HttpRequestException")));
        var escaping = await Post("harness-throw", "", "{}");
        Check("an exception escaping to the exception handler: the general 500 answer without its text", escaping.Status == 500 && !throwSecrets.Any(escaping.Body.Contains), escaping.Body);
        await Task.Delay(300);
        Check("the exception handler's own log entry for it exists (sanitised, not suppressed)", allLevels.Messages.Any(m => m.Contains("Microsoft.AspNetCore.Diagnostics") && m.Contains("System.InvalidOperationException")));
        Check("no synthetic exception text (outer or inner) in any log entry at any level",
            !allLevels.Messages.Any(m => m.Contains(syntheticOuter) || m.Contains(syntheticInner) || throwSecrets.Any(m.Contains)));

        // Provider error answers with a marker in the body: never logged, never shown.
        Secret($"{rawMarker}-token", "raw provider response");
        Secret($"{rawMarker}-user", "raw provider response");
        fake.AnswerError("https://oauth2.googleapis.com/token", HttpStatusCode.BadRequest, $"{{\"error\":\"invalid_grant\",\"error_description\":\"{rawMarker}-token\"}}");
        var (googleState, googleCorrelation) = await Start("Google");
        var tokenFailure = await Callback("Google", $"code=harness-fake-code-{Guid.NewGuid():N}&state={Uri.EscapeDataString(googleState)}", googleCorrelation);
        Check("a provider token error ends as externalLogin=failed", tokenFailure.Location == $"{Frontend}/?externalLogin=failed", tokenFailure.Location);
        fake.Answer("https://github.com/login/oauth/access_token", $$"""{"access_token":"{{FakeAccessToken}}","token_type":"Bearer"}""");
        fake.AnswerError(GitHubIdentityAdapter.UserEndpoint, HttpStatusCode.InternalServerError, $"{{\"message\":\"{rawMarker}-user\"}}");
        var (gitHubState, gitHubCorrelation) = await Start("GitHub");
        var userFailure = await Callback("GitHub", $"code=harness-fake-code-{Guid.NewGuid():N}&state={Uri.EscapeDataString(gitHubState)}", gitHubCorrelation);
        Check("a GitHub /user error ends as externalLogin=failed", userFailure.Location == $"{Frontend}/?externalLogin=failed", userFailure.Location);
        await Task.Delay(300);
        Check("the provider error bodies are in no log message at the configured levels", !logs.Messages.Any(m => m.Contains(rawMarker)));
    });

    await Run("Endpoints: concurrent requests with the same sign-in", async () =>
    {
        // (a) A returning user: one request is held inside the service; every other request with the same cookie
        //     gets 409 inProgress and changes nothing.
        var key = NewKey();
        var email = NewEmail("http-race");
        var id = await NewExternalUser("Google", key, email);
        var cookie = await ProviderSignIn("Google", key, email);
        var (reached, gate) = PauseNextCommand();
        var winner = Post("complete", cookie, "{}");
        await reached.WaitAsync(TimeSpan.FromSeconds(10));
        var losers = await Task.WhenAll(Enumerable.Range(0, 18).Select(i => Post(i % 3 == 0 ? "complete" : i % 3 == 1 ? "register" : "link", cookie, i % 3 == 1 ? PackageBody("PRO") : i % 3 == 2 ? Password("Test1234") : "{}")));
        Check("18 concurrent complete/register/link while one request holds the state: all 409 inProgress",
            losers.All(l => l.Status == 409 && l.Json("status") == "inProgress"), string.Join(" ", losers.Select(l => l.Status)));
        Check("no losing request deleted the cookie or got a token", losers.All(l => l.ExternalCookie == "" && l.Token == ""));
        gate.SetResult();
        var won = await winner;
        Check("the holder then finishes normally with a token", won.Status == 200 && (await Me(won.Token)).Id == id, $"{won.Status} {won.Body}");
        var replay = await Post("complete", cookie, "{}");
        Check("replay after completion: 401 signInExpired, cookie deleted", replay.Status == 401 && replay.Cleared);

        // (b) A held registration, with concurrent link and complete on the same cookie.
        var regEmail = NewEmail("http-race-register");
        var regCookie = await ProviderSignIn("GitHub", NewKey(), regEmail);
        (reached, gate) = PauseNextCommand();
        var registering = Post("register", regCookie, PackageBody("PRO"));
        await reached.WaitAsync(TimeSpan.FromSeconds(10));
        var others = await Task.WhenAll(Post("link", regCookie, Password("Test1234")), Post("complete", regCookie, "{}"), Post("register", regCookie, PackageBody("GOLD")));
        Check("link, complete and another register during the held registration: all 409 inProgress, cookie kept",
            others.All(o => o.Status == 409 && o.ExternalCookie == ""), string.Join(" ", others.Select(o => o.Status)));
        gate.SetResult();
        var reg = await registering;
        Check("the held registration completes: one account with PRO", reg.Status == 200 && await UserCount(regEmail) == "1"
            && await Sql($"""SELECT "CurrentPackage" FROM "AspNetUsers" WHERE "NormalizedEmail" = upper('{regEmail}')""") == "PRO", $"{reg.Status} {reg.Body}");

        // (c) No pause: 12 registrations at the same moment with one cookie.
        var burstEmail = NewEmail("http-burst");
        var burstCookie = await ProviderSignIn("Google", NewKey(), burstEmail);
        var burst = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Post("register", burstCookie, PackageBody("FREE"))));
        Check("12 simultaneous registrations with one cookie: exactly one token, the rest 409 or 401",
            burst.Count(b => b.Token != "") == 1 && burst.Where(b => b.Token == "").All(b => b.Status is 409 or 401), string.Join(" ", burst.Select(b => b.Status)));
        Check("exactly one account, and no orphans", await UserCount(burstEmail) == "1" && await Orphans() == "0");
    });

    await Run("Endpoints: unexpected failure rolls back, revokes and issues nothing", async () =>
    {
        var email = NewEmail("http-failure");
        var cookie = await ProviderSignIn("GitHub", NewKey(), email);
        failures.FailInsertInto = "AspNetUserLogins";
        var before = await LastActivityId();
        var failed = await Post("register", cookie, PackageBody("GOLD"));
        failures.FailInsertInto = null;
        Check("500 with only {\"status\":\"error\"}; cookie deleted; no token", failed.Status == 500 && failed.Body == "{\"status\":\"error\"}" && failed.Cleared && failed.Token == "", $"{failed.Status} {failed.Body}");
        Check("full rollback: no user, no login, no orphans", await UserCount(email) == "0" && await Orphans() == "0");
        // The row of the failed request itself is read before the replay below adds its own (401) row.
        Check("logged as an unsuccessful auth.external_register with status 500",
            await ActivityAfter(before, "auth.external_register") == "auth.external_register|-|Anonymous|false|500|-|-|Provider GitHub; unexpected error");
        var replayBefore = await LastActivityId();
        Check("the state was revoked: the same cookie gets 401", (await Post("register", cookie, PackageBody("GOLD"))).Status == 401);
        Check("the replay is logged separately, as 401 (exactly one row each)",
            await ActivityAfter(replayBefore, "auth.external_register") == "auth.external_register|-|Anonymous|false|401|-|-|Provider GitHub; sign-in already used or expired"
            && await Sql($"""SELECT count(*) FROM "ActivityLogs" WHERE "Id" > {before} AND "Action" LIKE 'auth.external%'""") == "2");
        Check("the server log has the error with its exception type, but no exception message (safeguard C)",
            logs.Messages.Any(m => m.Contains("External sign-in failed unexpectedly") && m.Contains("System.InvalidOperationException"))
            && !logs.Messages.Any(m => m.Contains("simulated failure")) && !allLevels.Messages.Any(m => m.Contains("simulated failure")));
        Check("the client gets no exception text", !failed.Body.Contains("simulated"));
    });

    await Run("Endpoints: a cancelled request issues no token and revokes the state", async () =>
    {
        var email = NewEmail("http-cancel");
        var cookie = await ProviderSignIn("Google", NewKey(), email);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        failures.BeforeNextCommand = async () =>
        {
            var aborted = accessor.HttpContext!.RequestAborted;
            reached.TrySetResult();
            try { await Task.Delay(TimeSpan.FromSeconds(15), aborted); } catch (OperationCanceledException) { }
        };
        var before = await LastActivityId();
        using var cancel = new CancellationTokenSource();
        var request = Post("register", cookie, PackageBody("PRO"), cancel.Token);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancel.Cancel();
        try { await request; } catch (OperationCanceledException) { }
        var row = await ActivityAfter(before, "auth.external_register");
        Check("the server noticed the cancellation: no token issued, logged as not successful", row.EndsWith("Provider Google; request cancelled, no token issued") && row.Contains("|false|"), row);
        Check("the state was revoked: the same cookie gets 401", (await Post("register", cookie, PackageBody("PRO"))).Status == 401);
        Check("known limitation, as designed: the committed account exists and is found at the next provider sign-in", await UserCount(email) == "1");
    });

    // Expiry tests last: they move the harness clock forward.
    await Run("Endpoints: expiry", async () =>
    {
        var cookie = await ProviderSignIn("Google", NewKey(), NewEmail("http-expired"));
        clock.Advance(TimeSpan.FromMinutes(11));
        var expired = await Post("complete", cookie, "{}");
        Check("an external cookie older than 10 minutes: 401 signInExpired, deleted", expired.Status == 401 && expired.Json("status") == "signInExpired" && expired.Cleared, expired.Body);

        // The state expires while the registration runs: the account is committed, but Complete fails, so no token.
        var key = NewKey();
        var email = NewEmail("http-expires-during");
        var during = await ProviderSignIn("GitHub", key, email);
        failures.BeforeNextCommand = () => { clock.Advance(TimeSpan.FromMinutes(11)); return Task.CompletedTask; };
        var before = await LastActivityId();
        var reply = await Post("register", during, PackageBody("PRO"));
        Check("state expired during the operation: 401 signInExpired, cookie deleted, NO token", reply.Status == 401 && reply.Json("status") == "signInExpired" && reply.Cleared && reply.Token == "" && !reply.Body.Contains("accessToken"), $"{reply.Status} {reply.Body}");
        Check("the database commit happened (documented: no atomicity across database and state store)", await UserCount(email) == "1");
        Check("logged as not successful, with the reason", (await ActivityAfter(before, "auth.external_register")).EndsWith("registered, but the sign-in expired before completion; no token issued"));
        var recovered = await Post("complete", await ProviderSignIn("GitHub", key, email), "{}");
        Check("recovery: the next provider sign-in finds the committed account and returns a token", recovered.Status == 200 && (await Me(recovered.Token)).Email == email, recovered.Body);

        // A retryable answer when the state expired meanwhile must not invite a retry with the dead cookie.
        var localEmail = NewEmail("http-expires-retry");
        await LocalUser(localEmail);
        var retryCookie = await ProviderSignIn("Google", NewKey(), localEmail);
        failures.BeforeNextCommand = () => { clock.Advance(TimeSpan.FromMinutes(11)); return Task.CompletedTask; };
        var wrong = await Post("link", retryCookie, Password("WrongPass9"));
        Check("wrong password after the state expired: 401 signInExpired (not wrongPassword), cookie deleted", wrong.Status == 401 && wrong.Json("status") == "signInExpired" && wrong.Cleared, $"{wrong.Status} {wrong.Body}");
    });

    await Run("Endpoints: browser session mode (?useCookies=true) for complete, register and link", async () =>
    {
        string Pair(Reply r) => r.SessionCookie.Split(';')[0];
        bool SessionCookieLooksRight(Reply r)
        {
            var parts = r.SessionCookie.Split(';').Select(p => p.Trim().ToLowerInvariant()).ToArray();
            return r.SessionCookie.StartsWith("PhotoApp.Session=CfDJ8") && parts.Contains("path=/") && parts.Contains("httponly")
                && parts.Contains("samesite=strict") && parts.Contains("secure") && !parts.Any(p => p.StartsWith("expires=") || p.StartsWith("domain=") || p.StartsWith("max-age="));
        }
        async Task<(string Id, string[] Roles)> MeBySession(string session)
        {
            var me = await Get("/api/auth/me", cookie: session);
            if (me.Status != 200) return ("", []);
            using var json = JsonDocument.Parse(me.Body);
            return (json.RootElement.GetProperty("id").GetString()!, json.RootElement.GetProperty("roles").EnumerateArray().Select(r => r.GetString()!).Order().ToArray());
        }
        bool NoTokens(Reply r) => r.Token == "" && !r.Body.Contains("accessToken") && !r.Body.Contains("refreshToken");

        // New user: complete names the next step, register signs in with the session cookie.
        var email = NewEmail("cookie-register");
        var key = NewKey();
        var cookie = await ProviderSignIn("GitHub", key, email);
        var first = await Post("complete?useCookies=true", cookie, "{}");
        Check("complete (new user) in cookie mode: 200 registrationRequired, no session cookie, no token",
            first.Status == 200 && first.Json("status") == "registrationRequired" && first.SessionCookie == "" && NoTokens(first), $"{first.Status} {first.Body}");
        var before = await LastActivityId();
        var registered = await Post("register?useCookies=true", cookie, PackageBody("PRO"));
        Check("register in cookie mode: 204 without a body, the external cookie is deleted", registered.Status == 204 && registered.Body == "" && registered.Cleared, $"{registered.Status} {registered.Body}");
        Check("... no access or refresh token anywhere in the answer", NoTokens(registered));
        Check("... the session cookie: HttpOnly, SameSite=Strict, path=/, Secure, host-only, no expiry date", SessionCookieLooksRight(registered), registered.SessionCookie);
        Check("... not cacheable", registered.CacheControl.Contains("no-store"), registered.CacheControl);
        var (id, roles) = await MeBySession(Pair(registered));
        Check("/api/auth/me with only the session cookie: the new PRO account with role User",
            id != "" && roles.SequenceEqual(["User"]) && (await Row(id)).Contains("|PRO|") && await UserIdByEmail(email) == id, $"{id} {string.Join(",", roles)}");
        Check("activity: successful auth.external_register by the new user, status 204",
            await ActivityAfter(before, "auth.external_register") == $"auth.external_register|{id}|User|true|204|User|{id}|Provider GitHub; registered with package PRO");
        var replay = await Post("register?useCookies=true", cookie, PackageBody("PRO"));
        var replayComplete = await Post("complete?useCookies=true", cookie, "{}");
        Check("replay of the used external cookie in cookie mode: 401 signInExpired, no session cookie, still one account",
            replay.Status == 401 && replay.Json("status") == "signInExpired" && replay.SessionCookie == "" && replayComplete.Status == 401 && replayComplete.SessionCookie == "" && await UserCount(email) == "1",
            $"{replay.Status} {replayComplete.Status}");

        // Returning user.
        var returning = await Post("complete?useCookies=true", await ProviderSignIn("GitHub", key, email), "{}");
        Check("returning user, complete in cookie mode: 204, a session cookie for the same account, no token",
            returning.Status == 204 && returning.Body == "" && SessionCookieLooksRight(returning) && (await MeBySession(Pair(returning))).Id == id, $"{returning.Status} {returning.Body}");
        var bearer = await Post("complete", await ProviderSignIn("GitHub", key, email), "{}");
        Check("the same sign-in without useCookies: the bearer token JSON as before, no session cookie",
            bearer.Status == 200 && bearer.Token != "" && bearer.Json("refreshToken") != "" && bearer.SessionCookie == "" && (await Me(bearer.Token)).Id == id, $"{bearer.Status}");

        // Existing password account: link with the password.
        var localEmail = NewEmail("cookie-link");
        var localId = await LocalUser(localEmail, "GOLD");
        var linkCookie = await ProviderSignIn("Google", NewKey(), localEmail);
        var needLink = await Post("complete?useCookies=true", linkCookie, "{}");
        Check("complete (password account) in cookie mode: 200 linkRequired, no session cookie", needLink.Status == 200 && needLink.Json("status") == "linkRequired" && needLink.SessionCookie == "", needLink.Body);
        var wrong = await Post("link?useCookies=true", linkCookie, Password("WrongPass1"));
        Check("link with a wrong password in cookie mode: 400 wrongPassword, no session cookie, no login",
            wrong.Status == 400 && wrong.Json("status") == "wrongPassword" && wrong.SessionCookie == "" && await Logins(localId) == "", wrong.Body);
        var linked = await Post("link?useCookies=true", linkCookie, Password("Test1234"));
        var linkedMe = await MeBySession(Pair(linked));
        Check("link with the correct password in cookie mode: 204, session cookie for the existing account, roles unchanged",
            linked.Status == 204 && linked.Body == "" && linked.Cleared && SessionCookieLooksRight(linked) && linkedMe.Id == localId && linkedMe.Roles.SequenceEqual(["User"]), $"{linked.Status} {linked.Body}");

        // CSRF and wrong input: refused before the sign-in state is used.
        var csrfEmail = NewEmail("cookie-csrf");
        var csrfCookie = await ProviderSignIn("GitHub", NewKey(), csrfEmail);
        foreach (var origin in new[] { (string?)null, "http://evil.example", "null", Frontend + "/" })
        {
            var refused = await Post("register?useCookies=true", csrfCookie, PackageBody("FREE"), origin: origin);
            Check($"cookie mode with Origin '{origin ?? "(none)"}': 403 from the session guard, no session cookie, no account",
                refused.Status == 403 && refused.Body == SessionOriginGuard.RefusedMessage && refused.SessionCookie == "" && refused.ExternalCookie == "" && await UserCount(csrfEmail) == "0", $"{refused.Status} {refused.Body}");
        }
        var badValue = await Post("register?useCookies=maybe", csrfCookie, PackageBody("FREE"));
        Check("an invalid useCookies value: 400 before the operation, no account, no session cookie",
            badValue.Status == 400 && badValue.SessionCookie == "" && await UserCount(csrfEmail) == "0", $"{badValue.Status}");
        var stillValid = await Post("register?useCookies=true", csrfCookie, PackageBody("FREE"));
        Check("the refused requests did not use up the sign-in: the correct request then succeeds (204, session cookie)",
            stillValid.Status == 204 && SessionCookieLooksRight(stillValid) && await UserCount(csrfEmail) == "1", $"{stillValid.Status} {stillValid.Body}");

        // A locked account gets no session.
        var lockedEmail = NewEmail("cookie-locked");
        var lockedKey = NewKey();
        var lockedId = await NewExternalUser("Google", lockedKey, lockedEmail);
        await Sql($"""UPDATE "AspNetUsers" SET "LockoutEnd" = now() + interval '1 hour' WHERE "Id" = '{lockedId}'""");
        var locked = await Post("complete?useCookies=true", await ProviderSignIn("Google", lockedKey, lockedEmail), "{}");
        Check("a locked account in cookie mode: 403 lockedOut, no session cookie", locked.Status == 403 && locked.Json("status") == "lockedOut" && locked.SessionCookie == "", $"{locked.Status} {locked.Body}");
        await Sql($"""UPDATE "AspNetUsers" SET "LockoutEnd" = NULL WHERE "Id" = '{lockedId}'""");
    });

    await Run("Endpoints: no secrets in answers, activity logs or the application log", async () =>
    {
        await Task.Delay(500);
        var values = secrets.Keys.ToList();
        string Kinds(IEnumerable<string> found) => string.Join(", ", found.Select(v => secrets[v]).Distinct().Order());
        var tokenAnswers = responseBodies.Where(b => b.Contains("\"accessToken\"")).ToList();
        var otherAnswers = responseBodies.Except(tokenAnswers).ToList();
        var leakedInAnswers = values.Where(v => secrets[v] != "email" && otherAnswers.Any(b => b.Contains(v))).ToList();
        Check("no answer contains a password, provider key, code, OAuth state, provider token, client secret, cookie value or raw provider data",
            leakedInAnswers.Count == 0, Kinds(leakedInAnswers));
        var emailsInExternalAnswers = values.Where(v => secrets[v] == "email" && externalAnswers.Any(b => b.Contains(v))).ToList();
        Check("no answer of an external sign-in endpoint contains an email", emailsInExternalAnswers.Count == 0, emailsInExternalAnswers.Count.ToString());
        var leakedInTokenAnswers = values.Where(v => !secrets[v].StartsWith("application") && tokenAnswers.Any(b => b.Contains(v))).ToList();
        Check("token answers contain nothing but the application tokens", leakedInTokenAnswers.Count == 0, Kinds(leakedInTokenAnswers));
        Check("every token answer of the external endpoints has Cache-Control: no-store",
            externalTokenReplies.Count >= 10 && externalTokenReplies.All(r => r.CacheControl.Contains("no-store")), $"{externalTokenReplies.Count} {string.Join(" / ", externalTokenReplies.Select(r => r.CacheControl).Distinct())}");

        var activityText = await Sql("""SELECT coalesce(string_agg(coalesce("Details", '') || ' ' || coalesce("TargetId", '') || ' ' || coalesce("UserId", ''), E'\n'), '') FROM "ActivityLogs" WHERE "Action" LIKE 'auth.external%'""");
        var leakedInActivities = values.Where(v => activityText.Contains(v)).ToList();
        Check("no auth.external_* activity row contains any sensitive value", leakedInActivities.Count == 0, Kinds(leakedInActivities));
        // HTTP 200 intermediate answers (registration or password required) and HTTP 302 failed or cancelled provider
        // callbacks are both "not successful"; they must be told apart by action, status and details.
        Check("intermediate answers are distinguishable from failures: every not-successful HTTP 200 row says why no sign-in happened",
            await Sql("""SELECT count(*) FROM "ActivityLogs" WHERE "Action" LIKE 'auth.external%' AND NOT "IsSuccessful" AND "StatusCode" = 200 AND "Details" NOT LIKE '%not signed in' AND "Details" NOT LIKE '%no token issued'""") == "0"
            && await Sql("""SELECT count(*) FROM "ActivityLogs" WHERE "Action" LIKE 'auth.external%' AND "Details" LIKE '%not signed in' AND ("IsSuccessful" OR "StatusCode" <> 200 OR "Action" = 'auth.external_failed')""") == "0"
            && await Sql("""SELECT count(*) FROM "ActivityLogs" WHERE "Action" LIKE 'auth.external%' AND NOT "IsSuccessful" AND "StatusCode" = 200 AND "Details" LIKE '%not signed in'""") != "0");
        Check("every HTTP 302 row is a failed or cancelled provider callback (auth.external_failed, not successful)",
            await Sql("""SELECT count(*) FROM "ActivityLogs" WHERE "Action" LIKE 'auth.external%' AND "StatusCode" = 302 AND ("Action" <> 'auth.external_failed' OR "IsSuccessful" OR ("Details" NOT LIKE '%provider sign-in failed' AND "Details" NOT LIKE '%cancelled on the provider''s page'))""") == "0"
            && await Sql("""SELECT count(*) FROM "ActivityLogs" WHERE "Action" = 'auth.external_failed' AND "StatusCode" <> 302""") == "0"
            && await Sql("""SELECT count(*) FROM "ActivityLogs" WHERE "Action" = 'auth.external_failed'""") != "0");

        var configuredLogs = string.Join("\n", logs.Messages);
        Check("the application log captured the activities (the checks below are meaningful)", configuredLogs.Contains("Activity auth.external_register") && configuredLogs.Contains("Activity auth.external_failed"));
        var leakedInLogs = values.Where(v => configuredLogs.Contains(v)).ToList();
        Check("the application log (configured levels) contains no sensitive value", leakedInLogs.Count == 0, Kinds(leakedInLogs));

        // State IDs and reservation tokens are 43 random base64url characters and are never handed out, so no such
        // token may appear anywhere (they cannot be listed, so this looks for the shape).
        var token43 = new System.Text.RegularExpressions.Regex(@"(?<![A-Za-z0-9_-])(?=[A-Za-z0-9_-]*\d)(?=[A-Za-z0-9_-]*[a-z])(?=[A-Za-z0-9_-]*[A-Z])[A-Za-z0-9_-]{43}(?![A-Za-z0-9_-])");
        var shaped = new[] { string.Join("\n", otherAnswers), activityText, configuredLogs }.SelectMany(t => token43.Matches(t).Select(m => m.Value)).Distinct().ToList();
        Check("no state ID or reservation token (43-character random token) in answers, activity rows or the log", shaped.Count == 0, string.Join(", ", shaped.Select(v => v[..8] + "...")));

        // Safeguard C: the same with EVERY level enabled (Trace), including structured values, exceptions and scopes.
        var everything = string.Join("\n", allLevels.Messages);
        Check("the all-levels capture really saw Trace/Debug entries of the authentication handlers and request logs",
            allLevels.Messages.Any(m => m.StartsWith("Debug Microsoft.AspNetCore.Authentication") || m.StartsWith("Trace Microsoft.AspNetCore.Authentication"))
            && allLevels.Messages.Any(m => m.Contains("Microsoft.AspNetCore.Hosting.Diagnostics") && m.Contains("signin-google")));
        var leakedAtAnyLevel = values.Where(v => everything.Contains(v)).ToList();
        var categories = allLevels.Messages.Where(m => leakedAtAnyLevel.Any(m.Contains)).Select(m => m.Split(':')[0]).Distinct().Order();
        Check("with every log level enabled (Trace): no sensitive value in any message, structured value, exception or scope",
            leakedAtAnyLevel.Count == 0, $"{Kinds(leakedAtAnyLevel)} in {string.Join("; ", categories)}");
        Check("with every log level enabled: no callback query string in any request log", !allLevels.Messages.Any(m => m.Contains("Hosting.Diagnostics") && (m.Contains("?code=") || m.Contains("&state=") || m.Contains("QueryString=?"))));
        var shapedAnyLevel = token43.Matches(everything).Select(m => m.Value).Distinct().ToList();
        Check("with every log level enabled: no 43-character random token (state ID, reservation token, attempt or nonce)", shapedAnyLevel.Count == 0, string.Join(", ", shapedAnyLevel.Select(v => v[..8] + "...")));
        Check("every provider request went to the fake provider over https (no network)", fake.Requests.Count > 0 && fake.Requests.All(r => r.StartsWith("https://")));
    });
}
finally
{
    await api.StopAsync();
}

Console.WriteLine($"\n{pass} passed, {fail} failed");
return fail == 0 ? 0 : 1;

// Test-only Identity validator. It runs next to Identity's own validator and fails with the scripted codes:
//   CreateFailures  while a new user is being created (the user is not yet in the DbContext)
//   LoginFailures   while an external login is being added (an added AspNetUserLogins entry for this user exists)
// Keys are normalized (upper-case) emails.
class ScriptedUserValidator(AppDbContext context) : IUserValidator<ApplicationUser>
{
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string[]> CreateFailures = new();
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string[]> LoginFailures = new();

    public Task<IdentityResult> ValidateAsync(UserManager<ApplicationUser> manager, ApplicationUser user)
    {
        var key = (user.Email ?? "").ToUpperInvariant();
        var creating = context.Entry(user).State == EntityState.Detached;
        var addingLogin = context.ChangeTracker.Entries<IdentityUserLogin<string>>().Any(e => e.State == EntityState.Added && e.Entity.UserId == user.Id);
        var codes = creating && CreateFailures.TryGetValue(key, out var c) ? c
            : addingLogin && LoginFailures.TryGetValue(key, out var l) ? l
            : null;
        return Task.FromResult(codes is null
            ? IdentityResult.Success
            : IdentityResult.Failed(codes.Select(code => new IdentityError { Code = code, Description = "scripted test error" }).ToArray()));
    }
}

// One HTTP answer: status, body, the PhotoApp.External Set-Cookie header, Cache-Control and Location
// (and the Set-Cookie headers of the sign-in attempt cookie and the browser session cookie PhotoApp.Session).
record Reply(int Status, string Body, string ExternalCookie, string CacheControl, string Location, string AttemptCookie = "", string SessionCookie = "")
{
    public string Json(string name)
    {
        try
        {
            using var document = JsonDocument.Parse(Body);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? "" : "";
        }
        catch (JsonException) { return ""; }
    }
    public string Token => Json("accessToken");
    // The answer deleted the external cookie.
    public bool Cleared => ExternalCookie.StartsWith("PhotoApp.External=;") && ExternalCookie.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase);
}

// Stands in for Google and GitHub: answers only what a test configured, 400 for anything else, never the network.
class FakeProvider : HttpMessageHandler
{
    private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _answers = new();
    public List<string> Requests { get; } = new();
    public void Answer(string url, string json) { lock (_answers) _answers[url] = (HttpStatusCode.OK, json); }
    public void AnswerError(string url, HttpStatusCode status, string body) { lock (_answers) _answers[url] = (status, body); }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri?.GetLeftPart(UriPartial.Path) ?? "";
        lock (Requests) Requests.Add(url);
        (HttpStatusCode Status, string Body) answer;
        bool found;
        lock (_answers) found = _answers.TryGetValue(url, out answer);
        return Task.FromResult(!found
            ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"blocked_by_harness\"}") }
            : new HttpResponseMessage(answer.Status) { Content = new StringContent(answer.Body, System.Text.Encoding.UTF8, "application/json") });
    }
}

// A request body of unknown length: sent with Transfer-Encoding chunked, in 1,000-byte pieces.
class ChunkedContent(byte[] data) : HttpContent
{
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        for (var i = 0; i < data.Length; i += 1000)
        {
            await stream.WriteAsync(data.AsMemory(i, Math.Min(1000, data.Length - i)));
            await stream.FlushAsync();
        }
    }
    protected override bool TryComputeLength(out long length) { length = 0; return false; }
}

// The same capture, as a separate provider type so that it can get its own rule (every level).
class AllLevelLogs : CapturedLogs { }

class ManualClock(DateTimeOffset now) : TimeProvider
{
    private readonly object _lock = new();
    private DateTimeOffset _now = now;
    public override DateTimeOffset GetUtcNow() { lock (_lock) return _now; }
    public void Advance(TimeSpan by) { lock (_lock) _now += by; }
}

// Keeps every formatted log message (with the exception message) the API writes at the configured levels.
// Everything a log provider receives: formatted message, structured values, the exception (with inner exceptions)
// and the active scopes.
class CapturedLogs : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider? _scopes;
    public System.Collections.Concurrent.ConcurrentQueue<string> Messages { get; } = new();
    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;
    public ILogger CreateLogger(string category) => new Logger(this, category);
    public void Dispose() { }

    private sealed class Logger(CapturedLogs owner, string category) : ILogger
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
            owner.Messages.Enqueue(text.ToString());
        }
    }
}

class RecordingObserver : IActivityObserver
{
    public List<ActivityEvent> Events { get; } = new();
    public Task OnActivityAsync(ActivityEvent activity) { lock (Events) Events.Add(activity); return Task.CompletedTask; }
}

// Test-only: makes the next INSERT into one table fail, inside the service's transaction.
class FailureHooks : DbCommandInterceptor
{
    public volatile string? FailInsertInto;
    public bool Fired;
    // Runs once, just before the next row lock (SELECT ... FOR UPDATE) is sent, in its own scope and transaction.
    public volatile Func<Task>? BeforeFirstLock;
    // Runs once, just before the next command that is not an activity log insert (in the request that sends it).
    public volatile Func<Task>? BeforeNextCommand;
    // Replaces the next INSERT INTO "AspNetUserLogins" with this SQL, to cause a real PostgreSQL error.
    public volatile string? PostgresErrorSql;
    // The exception thrown by FailInsertInto (default: a plain "simulated failure").
    public volatile Exception? FailWith;

    private void Before(DbCommand command)
    {
        if (!command.CommandText.Contains("\"ActivityLogs\"") && Interlocked.Exchange(ref BeforeNextCommand, null) is { } next)
        {
            next().GetAwaiter().GetResult();
        }

        if (command.CommandText.Contains("FOR UPDATE") && Interlocked.Exchange(ref BeforeFirstLock, null) is { } beforeLock)
        {
            beforeLock().GetAwaiter().GetResult();
        }

        if (command.CommandText.Contains("INSERT INTO \"AspNetUserLogins\"") && Interlocked.Exchange(ref PostgresErrorSql, null) is { } sql)
        {
            command.CommandText = sql;
            command.Parameters.Clear();
        }

        var table = FailInsertInto;
        if (table is not null && command.CommandText.Contains($"INSERT INTO \"{table}\""))
        {
            Fired = true;
            throw FailWith ?? new InvalidOperationException($"simulated failure while inserting into {table}");
        }
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand c, CommandEventData e, InterceptionResult<int> r) { Before(c); return r; }
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<int> r, CancellationToken t = default) { Before(c); return ValueTask.FromResult(r); }
    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r) { Before(c); return r; }
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r, CancellationToken t = default) { Before(c); return ValueTask.FromResult(r); }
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

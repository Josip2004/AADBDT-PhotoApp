#:sdk Microsoft.NET.Sdk.Web
#:project ../../backend/PhotoApp.Api/PhotoApp.Api.csproj
#:property NoWarn=NU1903
#:property PublishAot=false

// Step 8B: package activation logging vs. transactions, and observer isolation.
// Uses the real PhotoUploadService, SubscriptionService, ActivityPublisher and DatabaseActivityObserver
// against the DISPOSABLE test database only. Started by tests/scripts/run-tests.sh.
//   dotnet run --file activation-tests.cs                   runs the checks
//   dotnet run --file activation-tests.cs -- --migrate-only applies the EF migrations to the empty test database
// Every setting comes from environment variables. Anything missing or unexpected stops with exit code 2
// before any write. Migrations are applied here (with this guard) instead of "dotnet ef database update",
// because the design-time factory of the API reads the real .env file.
using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using PhotoApp.Api.Activity;
using PhotoApp.Api.Data;
using PhotoApp.Api.DTOs;
using PhotoApp.Api.Models;
using PhotoApp.Api.Photos;
using PhotoApp.Api.Subscription;

string cs, uploadsDir, image;
try
{
    (cs, uploadsDir, image) = await HarnessGuard.VerifyAsync();
}
catch (HarnessGuardException error)
{
    Console.WriteLine($"REFUSED: {error.Message}");
    return 2;
}

if (args.Contains("--migrate-only"))
{
    await using var migrateDb = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(cs).Options);
    await migrateDb.Database.MigrateAsync();
    Console.WriteLine($"migrations applied: {string.Join(", ", await migrateDb.Database.GetAppliedMigrationsAsync())}");
    return 0;
}

int pass = 0, fail = 0;
void Check(string name, bool ok, string detail = "") { if (ok) pass++; else fail++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(!ok && detail != "" ? "  -> " + detail : "")}"); }

async Task<string> Sql(string query)
{
    await using var c = new NpgsqlConnection(cs); await c.OpenAsync();
    await using var cmd = new NpgsqlCommand(query, c);
    return Convert.ToString(await cmd.ExecuteScalarAsync()) ?? "";
}

var hooks = new TestHooks(cs);
var recorder = new RecordingObserver();

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Path.GetDirectoryName(uploadsDir)! });
builder.Configuration["PhotoStorage:RootPath"] = uploadsDir;
// Step 9B.2: temporary upload files go to the suite's own folder next to the uploads folder (created by prepare in lib.sh).
builder.Configuration["PhotoUpload:TempPath"] = uploadsDir + "-temp";
// Step 9B.3: the test selects Local storage explicitly.
builder.Configuration["Storage:Provider"] = "Local";
builder.Logging.ClearProviders();
builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(cs).AddInterceptors(hooks));
builder.Services.AddSingleton<ISubscriptionStrategy, FreeStrategy>();
builder.Services.AddSingleton<ISubscriptionStrategy, ProStrategy>();
builder.Services.AddSingleton<ISubscriptionStrategy, GoldStrategy>();
builder.Services.AddScoped<SubscriptionService>();
builder.Services.AddScoped<PhotoUploadService>();
builder.Services.AddScoped<HashtagService>();
builder.Services.AddSingleton<ImageProcessor>();
// The application's own storage registration (Step 9B.3: chosen by Storage:Provider, created by the Factory Method).
builder.Services.AddPhotoStorage(builder.Configuration);
builder.Services.AddSingleton<UploadTempFolder>();
builder.Services.AddScoped<IActivityObserver, DatabaseActivityObserver>();
builder.Services.AddScoped<IActivityObserver, ApplicationLogObserver>();
builder.Services.AddSingleton<IActivityObserver>(recorder);
builder.Services.AddScoped<ActivityPublisher>();
var app = builder.Build();

async Task<string> NewUser(string name, string package)
{
    var id = Guid.NewGuid().ToString();
    await Sql($"""
        INSERT INTO "AspNetUsers" ("Id","UserName","NormalizedUserName","Email","NormalizedEmail","EmailConfirmed","PhoneNumberConfirmed","TwoFactorEnabled","LockoutEnabled","AccessFailedCount","CurrentPackage")
        VALUES ('{id}','{name}@test.local','{name.ToUpperInvariant()}@TEST.LOCAL','{name}@test.local','{name.ToUpperInvariant()}@TEST.LOCAL',false,false,false,true,0,'{package}')
        """);
    return id;
}

async Task<PhotoUploadResult> Upload(string userId)
{
    await using var scope = app.Services.CreateAsyncScope();
    var bytes = await File.ReadAllBytesAsync(image);
    var file = new FormFile(new MemoryStream(bytes), 0, bytes.Length, "File", "patches.png");
    return await scope.ServiceProvider.GetRequiredService<PhotoUploadService>().UploadAsync(userId, "harness", new PhotoUploadRequest { File = file, Description = "harness" });
}

Task<string> DbActivations(string userId) => Sql($"""SELECT count(*) FROM "ActivityLogs" WHERE "Action"='subscription.package_activated' AND "TargetId"='{userId}' AND "IsSuccessful" """);
Task<string> Package(string userId) => Sql($"""SELECT "CurrentPackage" || '|' || coalesce("PendingPackage",'') FROM "AspNetUsers" WHERE "Id"='{userId}'""");
int Recorded(string userId) => recorder.Events.Count(e => e.Action == ActivityActions.SubscriptionPackageActivated && e.TargetId == userId);
var filesBefore = Directory.GetFiles(uploadsDir).Length;

Check("connected to the disposable database", await Sql("SELECT current_database()") == "photoapp_regression_test");

// ---------- 1. Activation inside the upload transaction, transaction COMMITS ----------
Console.WriteLine("\n== Upload transaction commits");
var u1 = await NewUser("commit-" + Guid.NewGuid().ToString("N")[..6], "FREE");
await Sql($"""UPDATE "AspNetUsers" SET "PendingPackage"='PRO', "PendingPackageEffectiveAtUtc"=now() + interval '1 day' WHERE "Id"='{u1}'""");
hooks.MakeDueAtLockFor = u1;   // the first (non-transactional) check sees the package as not due yet
var r1 = await Upload(u1);
hooks.Reset();
Check("upload succeeded", r1.StatusCode == 201, $"{r1.StatusCode} {r1.Error}");
Check("activation really happened inside the transaction (lock hook fired)", hooks.LockHookFired);
Check("package is PRO, nothing pending", await Package(u1) == "PRO|", await Package(u1));
Check("exactly one activation event reached the observers", Recorded(u1) == 1, Recorded(u1).ToString());
Check("exactly one successful activation row in ActivityLogs", await DbActivations(u1) == "1");
var ev1 = recorder.Events.Single(e => e.Action == ActivityActions.SubscriptionPackageActivated && e.TargetId == u1);
Check("event: System actor, no user, user is the target", ev1.ActorRole == ActorRoles.System && ev1.UserId is null && ev1.TargetType == ActivityTargets.User && ev1.IsSuccessful);
var r1b = await Upload(u1);
Check("next upload does not publish the activation again", r1b.StatusCode == 201 && Recorded(u1) == 1 && await DbActivations(u1) == "1");

// ---------- 2. Activation inside the upload transaction, transaction ROLLS BACK (exception) ----------
Console.WriteLine("\n== Upload transaction rolls back after an error");
var u2 = await NewUser("rollback-" + Guid.NewGuid().ToString("N")[..6], "FREE");
await Sql($"""UPDATE "AspNetUsers" SET "PendingPackage"='PRO', "PendingPackageEffectiveAtUtc"=now() + interval '1 day' WHERE "Id"='{u2}'""");
hooks.MakeDueAtLockFor = u2;
hooks.FailUploadHistoryInsert = true;   // fails after the activation, inside the same transaction
var r2 = await Upload(u2);
hooks.Reset();
Check("upload failed with 500", r2.StatusCode == 500, $"{r2.StatusCode} {r2.Error}");
Check("activation ran inside the transaction before the failure", hooks.LockHookFired && hooks.HistoryInsertFailed);
Check("activation was rolled back (still FREE, PRO still pending)", await Package(u2) == "FREE|PRO", await Package(u2));
Check("no activation event reached any observer", Recorded(u2) == 0, Recorded(u2).ToString());
Check("no activation row in ActivityLogs", await DbActivations(u2) == "0");
Check("no photo and no upload history saved", await Sql($"""SELECT count(*) FROM "Photos" WHERE "OwnerId"='{u2}'""") == "0" && await Sql($"""SELECT count(*) FROM "UploadHistories" WHERE "UserId"='{u2}'""") == "0");
// The package is still due, so the next request activates it for real and reports it once.
await using (var scope = app.Services.CreateAsyncScope())
{
    var sub = await scope.ServiceProvider.GetRequiredService<SubscriptionService>().GetSubscriptionAsync(u2);
    Check("next request activates PRO for real", sub?.CurrentPackage == "PRO");
}
Check("that real activation is reported exactly once", Recorded(u2) == 1 && await DbActivations(u2) == "1");

// ---------- 3. Activation inside the transaction, rolled back by the in-transaction limit check (403) ----------
Console.WriteLine("\n== Upload transaction rolls back because the limit is reached inside it");
var u3 = await NewUser("limit-" + Guid.NewGuid().ToString("N")[..6], "FREE");
await Sql($"""UPDATE "AspNetUsers" SET "PendingPackage"='PRO', "PendingPackageEffectiveAtUtc"=now() + interval '1 day' WHERE "Id"='{u3}'""");
hooks.MakeDueAtLockFor = u3;
hooks.FillQuotaAtLock = 10;   // another request "uploaded" 10 photos meanwhile: PRO allows 10 per day
var r3 = await Upload(u3);
hooks.Reset();
Check("upload rejected with 403 inside the transaction", r3.StatusCode == 403 && (r3.Error ?? "").Contains("10 uploads per day"), $"{r3.StatusCode} {r3.Error}");
Check("activation was rolled back (still FREE, PRO pending)", await Package(u3) == "FREE|PRO", await Package(u3));
Check("no activation event and no activation row", Recorded(u3) == 0 && await DbActivations(u3) == "0");

// ---------- 4. SubscriptionService directly: commit, rollback, duplicates ----------
Console.WriteLine("\n== SubscriptionService inside a caller's transaction");
var u4 = await NewUser("direct-" + Guid.NewGuid().ToString("N")[..6], "FREE");
await Sql($"""UPDATE "AspNetUsers" SET "PendingPackage"='GOLD', "PendingPackageEffectiveAtUtc"=now() - interval '1 second' WHERE "Id"='{u4}'""");
await using (var scope = app.Services.CreateAsyncScope())
{
    var ctx = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var sub = scope.ServiceProvider.GetRequiredService<SubscriptionService>();
    await using (var tx = await ctx.Database.BeginTransactionAsync())
    {
        await sub.CheckUploadLimitsAsync(u4, 1);
        Check("inside the open transaction nothing is published yet", Recorded(u4) == 0 && await DbActivations(u4) == "0");
        await tx.RollbackAsync();
    }
    sub.DiscardUncommittedActivations();
    await sub.PublishCommittedActivationsAsync();
    Check("after rollback + discard: nothing published, still FREE with GOLD pending", Recorded(u4) == 0 && await DbActivations(u4) == "0" && await Package(u4) == "FREE|GOLD");

    await using (var tx = await ctx.Database.BeginTransactionAsync())
    {
        await sub.CheckUploadLimitsAsync(u4, 1);
        await tx.CommitAsync();
    }
    await sub.PublishCommittedActivationsAsync();
    await sub.PublishCommittedActivationsAsync();   // a second call must not publish it again
    Check("after commit: published exactly once although publish was called twice", Recorded(u4) == 1 && await DbActivations(u4) == "1" && await Package(u4) == "GOLD|");
}
await using (var scope = app.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<SubscriptionService>().GetSubscriptionAsync(u4);
    Check("a later request does not activate or publish again", Recorded(u4) == 1 && await DbActivations(u4) == "1");
}

// Without a transaction the activation is committed by its own statement and published at once.
var u5 = await NewUser("noTx-" + Guid.NewGuid().ToString("N")[..6], "PRO");
await Sql($"""UPDATE "AspNetUsers" SET "PendingPackage"='FREE', "PendingPackageEffectiveAtUtc"=now() - interval '1 second' WHERE "Id"='{u5}'""");
await using (var scope = app.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<SubscriptionService>().GetSubscriptionAsync(u5);
    Check("no transaction: published immediately, exactly once", Recorded(u5) == 1 && await DbActivations(u5) == "1" && await Package(u5) == "FREE|");
}

// Concurrent requests for the same due activation: only one wins and only one event is published.
var u6 = await NewUser("race-" + Guid.NewGuid().ToString("N")[..6], "FREE");
await Sql($"""UPDATE "AspNetUsers" SET "PendingPackage"='GOLD', "PendingPackageEffectiveAtUtc"=now() - interval '1 second' WHERE "Id"='{u6}'""");
await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<SubscriptionService>().GetSubscriptionAsync(u6);
}));
Check("8 simultaneous requests: one activation event", Recorded(u6) == 1 && await DbActivations(u6) == "1" && await Package(u6) == "GOLD|", $"{Recorded(u6)} events");

// ---------- 5. Observer isolation ----------
Console.WriteLine("\n== A failing observer does not stop the others");
foreach (var throwingFirst in new[] { true, false })
{
    var rec = new RecordingObserver();
    var marker = "isolation-" + Guid.NewGuid().ToString("N")[..8];
    await using var scope = app.Services.CreateAsyncScope();
    var dbObserver = ActivatorUtilities.CreateInstance<DatabaseActivityObserver>(scope.ServiceProvider);
    IActivityObserver[] observers = throwingFirst
        ? new IActivityObserver[] { new ThrowingObserver(), dbObserver, rec }
        : new IActivityObserver[] { rec, dbObserver, new ThrowingObserver() };
    var publisher = new ActivityPublisher(observers, scope.ServiceProvider.GetRequiredService<ILogger<ActivityPublisher>>());
    Exception? escaped = null;
    try
    {
        await publisher.PublishAsync(new ActivityEvent { Action = ActivityActions.AuthMe, ActorRole = ActorRoles.Anonymous, StatusCode = 200, IsSuccessful = true, Details = marker });
    }
    catch (Exception e) { escaped = e; }
    Check($"throwing observer {(throwingFirst ? "first" : "last")}: no exception escapes the publisher", escaped is null, escaped?.Message ?? "");
    Check($"throwing observer {(throwingFirst ? "first" : "last")}: database observer still saved the event", await Sql($"""SELECT count(*) FROM "ActivityLogs" WHERE "Details"='{marker}'""") == "1");
    Check($"throwing observer {(throwingFirst ? "first" : "last")}: recording observer still received the event", rec.Events.Count(e => e.Details == marker) == 1);
}

// The database observer failing (database unreachable) must not stop the others either.
{
    var rec = new RecordingObserver();
    var badServices = new ServiceCollection();
    badServices.AddDbContext<AppDbContext>(o => o.UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=2"));
    var badProvider = badServices.BuildServiceProvider();
    var badDbObserver = new DatabaseActivityObserver(badProvider.GetRequiredService<IServiceScopeFactory>());
    await using var scope = app.Services.CreateAsyncScope();
    var publisher = new ActivityPublisher(new IActivityObserver[] { badDbObserver, rec }, scope.ServiceProvider.GetRequiredService<ILogger<ActivityPublisher>>());
    Exception? escaped = null;
    try { await publisher.PublishAsync(new ActivityEvent { Action = ActivityActions.AuthMe, StatusCode = 200, IsSuccessful = true, Details = "db-down" }); }
    catch (Exception e) { escaped = e; }
    Check("unreachable database: no exception escapes, the next observer still receives the event", escaped is null && rec.Events.Count(e => e.Details == "db-down") == 1);
}

// Two successful uploads (image + thumbnail each) = 4 new files. The two failed uploads must leave none.
Check("failed uploads left no files behind", Directory.GetFiles(uploadsDir).Length == filesBefore + 4, $"{filesBefore} -> {Directory.GetFiles(uploadsDir).Length}");

Console.WriteLine($"\n{pass} passed, {fail} failed");
return fail == 0 ? 0 : 1;

class RecordingObserver : IActivityObserver
{
    public List<ActivityEvent> Events { get; } = new();
    public Task OnActivityAsync(ActivityEvent activity) { lock (Events) Events.Add(activity); return Task.CompletedTask; }
}

class ThrowingObserver : IActivityObserver
{
    public Task OnActivityAsync(ActivityEvent activity) => throw new InvalidOperationException("observer failure for the test");
}

// Test-only hooks on the commands EF Core sends.
class TestHooks : DbCommandInterceptor
{
    private readonly string _cs;
    public TestHooks(string cs) { _cs = cs; }
    public string? MakeDueAtLockFor;
    public int FillQuotaAtLock;
    public bool FailUploadHistoryInsert;
    public bool LockHookFired;
    public bool HistoryInsertFailed;
    private static int _fakePhotoId;
    public void Reset() { MakeDueAtLockFor = null; FillQuotaAtLock = 0; FailUploadHistoryInsert = false; }

    private void Before(DbCommand command)
    {
        // Just before the upload locks the user row (inside its transaction), a separate committed
        // statement makes the scheduled package due. So the activation happens inside the transaction.
        if (MakeDueAtLockFor is not null && command.CommandText.Contains("FOR UPDATE"))
        {
            using var c = new NpgsqlConnection(_cs); c.Open();
            using var cmd = new NpgsqlCommand($"""UPDATE "AspNetUsers" SET "PendingPackageEffectiveAtUtc" = now() - interval '1 second' WHERE "Id"='{MakeDueAtLockFor}'""", c);
            cmd.ExecuteNonQuery();
            for (var i = 0; i < FillQuotaAtLock; i++)
            {
                using var ins = new NpgsqlCommand($"""INSERT INTO "UploadHistories" ("UserId","PhotoId","UploadedAtUtc") VALUES ('{MakeDueAtLockFor}', {-900000 - Interlocked.Increment(ref _fakePhotoId)}, now())""", c);
                ins.ExecuteNonQuery();
            }
            LockHookFired = true;
            MakeDueAtLockFor = null;
        }
        if (FailUploadHistoryInsert && command.CommandText.Contains("INSERT INTO \"UploadHistories\""))
        {
            HistoryInsertFailed = true;
            throw new InvalidOperationException("simulated database failure after the activation");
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

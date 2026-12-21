#:sdk Microsoft.NET.Sdk.Web
#:project ../../backend/PhotoApp.Api/PhotoApp.Api.csproj
#:property NoWarn=NU1903
#:property PublishAot=false

// Owners delete their own photos (DELETE /api/photos/{id}); administrators still use DELETE /api/admin/photos/{id}.
// Both use Photos/Services/PhotoDeleteService (the admin through DeletePhotoCommand).
// Against the DISPOSABLE test database only (tests/scripts/run-tests.sh, suite "photo-delete-harness", after a fresh
// database with migrations and seed.sql). A local HTTP server on 127.0.0.1 runs the real controllers, the real
// ActivityMiddleware and the real DatabaseActivityObserver. External sign-in is disabled.
// Storage: the real LocalPhotoStorage in HARNESS_UPLOADS (inside tests/output), and the real S3PhotoStorage with an
// in-memory fake S3 client (FakeS3 below: no network, no MinIO, no AWS). A test-only wrapper (SwitchableStorage)
// selects one of them, records every delete call and can simulate a storage failure. Production code is unchanged.
// The guard at the bottom is a copy of the one in registration-tests.cs.
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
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

// The upload temp folder: a new sibling of the uploads folder, inside the same run folder in tests/output.
var tempDir = uploads.TrimEnd(Path.DirectorySeparatorChar) + "-temp";
Directory.CreateDirectory(tempDir);

var storage = new SwitchableStorage();
var fakeS3 = new FakeS3();

var web = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production", ContentRootPath = Path.GetDirectoryName(uploads)! });
web.Configuration.Sources.Clear();
web.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    ["ExternalAuth:Enabled"] = "false",          // external sign-in is off, as in every test API
    ["PhotoStorage:RootPath"] = uploads,         // only the verified folder inside tests/output
    ["PhotoUpload:TempPath"] = tempDir,
    ["Storage:Provider"] = "Local",
    ["Logging:LogLevel:Default"] = "Warning",
});
web.Logging.ClearProviders();
web.WebHost.UseUrls("http://127.0.0.1:0");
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
web.Services.AddPhotoAppAuthentication(web.Configuration, "http://localhost:5173");
web.Services.AddAuthorization();
// The services of Program.cs that these controllers need.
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
web.Services.AddSingleton<ImageProcessor>();
web.Services.AddPhotoStorage(web.Configuration);
web.Services.AddSingleton<UploadTempFolder>();
// The test wrapper replaces the reader, writer and deleter (the last registration is the one that is used).
web.Services.AddSingleton<IPhotoFileReader>(storage);
web.Services.AddSingleton<IPhotoFileWriter>(storage);
web.Services.AddSingleton<IPhotoFileDeleter>(storage);
web.Services.AddScoped<AdminUserQueryService>();
web.Services.AddScoped<AdminPhotoQueryService>();
web.Services.AddScoped<AdminCommandFactory>();
web.Services.AddScoped<AdminCommandInvoker>();
web.Services.AddScoped<AdminActivityQueryService>();
web.Services.AddScoped<AdminUserStatisticsService>();
web.Services.AddScoped<IActivityObserver, DatabaseActivityObserver>();
web.Services.AddScoped<ActivityPublisher>();
web.Services.AddControllers().ConfigureApplicationPartManager(manager =>
{
    if (!manager.ApplicationParts.Any(part => part.Name == typeof(PhotosController).Assembly.GetName().Name))
    {
        manager.ApplicationParts.Add(new AssemblyPart(typeof(PhotosController).Assembly));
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

var localStorage = (LocalPhotoStorage)api.Services.GetRequiredService<IPhotoStorage>();
var s3Storage = new S3PhotoStorage(fakeS3, "photoapp-harness-bucket", api.Services.GetRequiredService<ILogger<S3PhotoStorage>>());
storage.Inner = localStorage;
await api.StartAsync();

await using (var scope = api.Services.CreateAsyncScope())
{
    var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
    foreach (var role in new[] { "User", "Admin" })
    {
        if (!await roles.RoleExistsAsync(role)) await roles.CreateAsync(new IdentityRole(role));
    }
}

using var http = new HttpClient { BaseAddress = new Uri(api.Urls.Single()), Timeout = TimeSpan.FromSeconds(60) };
Check("test server listens only on 127.0.0.1", new Uri(api.Urls.Single()).Host == "127.0.0.1");
var run = Guid.NewGuid().ToString("N")[..6];
const string Password = "Test1234";
var imageBytes = await File.ReadAllBytesAsync(image);

// Registers a user through the API (optionally makes them an administrator) and returns the login token and user ID.
async Task<(string Token, string Id)> NewUser(string name, string package, bool admin = false)
{
    var email = $"{name}-{run}@test.local";
    using (var response = await http.PostAsJsonAsync("/api/auth/register", new { email, password = Password, package }))
    {
        if (response.StatusCode != HttpStatusCode.Created) throw new InvalidOperationException($"registration of {name} failed: {(int)response.StatusCode}");
    }
    if (admin)
    {
        await Sql("""
            INSERT INTO "AspNetUserRoles" ("UserId", "RoleId")
            SELECT u."Id", r."Id" FROM "AspNetUsers" u, "AspNetRoles" r WHERE u."NormalizedEmail" = upper(@e) AND r."Name" = 'Admin'
            """, ("e", email));
    }
    using var login = await http.PostAsJsonAsync("/api/auth/login", new { email, password = Password });
    using var json = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
    var id = await Sql("""SELECT "Id" FROM "AspNetUsers" WHERE "NormalizedEmail" = upper(@e)""", ("e", email));
    return (json.RootElement.GetProperty("accessToken").GetString()!, id);
}

async Task<int> Upload(string token, string description, params string[] hashtags)
{
    using var form = new MultipartFormDataContent();
    var file = new ByteArrayContent(imageBytes);
    file.Headers.ContentType = new("image/png");
    form.Add(file, "File", "patches.png");
    form.Add(new StringContent(description), "Description");
    foreach (var hashtag in hashtags) form.Add(new StringContent(hashtag), "Hashtags");
    using var request = new HttpRequestMessage(HttpMethod.Post, "/api/photos/upload") { Content = form };
    request.Headers.Authorization = new("Bearer", token);
    using var response = await http.SendAsync(request);
    var body = await response.Content.ReadAsStringAsync();
    if (response.StatusCode != HttpStatusCode.Created) throw new InvalidOperationException($"upload failed: {(int)response.StatusCode} {body}");
    using var json = JsonDocument.Parse(body);
    return json.RootElement.GetProperty("id").GetInt32();
}

async Task<(int Status, string Body)> Send(HttpMethod method, string url, string? token, HttpContent? content = null)
{
    using var request = new HttpRequestMessage(method, url) { Content = content };
    if (token is not null) request.Headers.Authorization = new("Bearer", token);
    using var response = await http.SendAsync(request);
    return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
}

Task<(int Status, string Body)> OwnerDelete(int id, string? token, HttpContent? body = null) => Send(HttpMethod.Delete, $"/api/photos/{id}", token, body);
Task<(int Status, string Body)> AdminDelete(int id, string? token) => Send(HttpMethod.Delete, $"/api/admin/photos/{id}", token);

Task<string> PhotoExists(int id) => Sql("""SELECT count(*) FROM "Photos" WHERE "Id" = @id""", ("id", id));
Task<string> StoredKey(int id) => Sql("""SELECT coalesce("StoredFilePath", '') FROM "Photos" WHERE "Id" = @id""", ("id", id));
Task<string> Links(int id) => Sql("""SELECT count(*) FROM "PhotoHashtags" WHERE "PhotoId" = @id""", ("id", id));
Task<string> History(int id) => Sql("""SELECT count(*) FROM "UploadHistories" WHERE "PhotoId" = @id""", ("id", id));
bool LocalFile(string key) => File.Exists(Path.Combine(uploads, key));
string Thumb(string key) => PhotoFileNames.ThumbnailKey(key);
int DeleteCalls(string key) => storage.Deleted.Count(k => k == key);

async Task<(int Uploaded, int Today, int Remaining, int RemainingToday)> Usage(string token)
{
    var (status, body) = await Send(HttpMethod.Get, "/api/subscription", token);
    if (status != 200) throw new InvalidOperationException($"subscription: {status}");
    using var json = JsonDocument.Parse(body);
    var root = json.RootElement;
    return (root.GetProperty("totalPhotosUploaded").GetInt32(), root.GetProperty("photosUploadedToday").GetInt32(),
        root.GetProperty("remainingTotalPhotos").GetInt32(), root.GetProperty("remainingUploadsToday").GetInt32());
}

// The newest activity row of an action for a photo, polled because it is written after the response.
async Task<string> Activity(string action, int photoId, DateTime since)
{
    for (var i = 0; i < 50; i++)
    {
        var row = await Sql("""
            -- PostgreSQL writes a boolean as true/false.
            SELECT "StatusCode" || '|' || "IsSuccessful" || '|' || "ActorRole" || '|' || coalesce("UserId", '') || '|' || coalesce("TargetType", '') || '|' || coalesce("TargetId", '') || '|' || coalesce("Details", '')
            FROM "ActivityLogs" WHERE "Action" = @a AND "TargetId" = @t AND "TimestampUtc" >= @since ORDER BY "Id" DESC LIMIT 1
            """, ("a", action), ("t", photoId.ToString()), ("since", since));
        if (row != "") return row;
        await Task.Delay(100);
    }
    return "";
}

var (owner, ownerId) = await NewUser("owner", "GOLD");
var (other, otherId) = await NewUser("other", "GOLD");
var (admin, _) = await NewUser("admin", "GOLD", admin: true);
var (freeUser, _) = await NewUser("free", "FREE");
Check("setup: three GOLD users (one administrator) and one FREE user", ownerId.Length > 0 && otherId.Length > 0 && ownerId != otherId);

// ---------------------------------------------------------------------------------------------------------
Section("1. Rejections change nothing");
var protectedPhoto = await Upload(owner, "Owner photo that others try to delete", "keepme");
var protectedKey = await StoredKey(protectedPhoto);
Check("setup: the photo, its thumbnail and its upload history exist", protectedKey.Length > 0 && LocalFile(protectedKey) && LocalFile(Thumb(protectedKey)) && await History(protectedPhoto) == "1");

var since = DateTime.UtcNow.AddSeconds(-1);
var anonymous = await OwnerDelete(protectedPhoto, null);
Check("anonymous: 401", anonymous.Status == 401, $"{anonymous.Status}");
var anonymousActivity = await Activity(ActivityActions.PhotoDelete, protectedPhoto, since);
Check("anonymous: activity 401, not successful, actor Anonymous, no user", anonymousActivity.StartsWith("401|false|Anonymous||Photo|"), anonymousActivity);

since = DateTime.UtcNow.AddSeconds(-1);
// The body claims that the other user is the owner. The API must ignore it: the owner comes from the database.
var notOwner = await OwnerDelete(protectedPhoto, other, JsonContent.Create(new { ownerId = otherId, isOwner = true }));
Check("another user (with a fake owner in the body): 403 'You can delete only your own photos.'", notOwner.Status == 403 && notOwner.Body == "You can delete only your own photos.", $"{notOwner.Status} {notOwner.Body}");
var notOwnerActivity = await Activity(ActivityActions.PhotoDelete, protectedPhoto, since);
Check("another user: activity 403 with the reason and that user's ID", notOwnerActivity == $"403|false|User|{otherId}|Photo|{protectedPhoto}|You can delete only your own photos.", notOwnerActivity);

var adminOnOwnerEndpoint = await OwnerDelete(protectedPhoto, admin);
Check("an administrator on the owner endpoint: 403 (other users' photos are deleted only through the admin endpoint)", adminOnOwnerEndpoint.Status == 403, $"{adminOnOwnerEndpoint.Status}");

var missingId = int.Parse(await Sql("""SELECT coalesce(max("Id"), 0) + 1000 FROM "Photos" """));
since = DateTime.UtcNow.AddSeconds(-1);
var missing = await OwnerDelete(missingId, owner);
Check("a photo that does not exist: 404 'Photo not found.'", missing.Status == 404 && missing.Body == "Photo not found.", $"{missing.Status} {missing.Body}");
Check("missing photo: activity 404", (await Activity(ActivityActions.PhotoDelete, missingId, since)).StartsWith($"404|false|User|{ownerId}|Photo|{missingId}|Photo not found."));

var notANumber = await Send(HttpMethod.Delete, "/api/photos/abc", owner);
Check("a non-numeric id does not reach the endpoint (404)", notANumber.Status == 404, $"{notANumber.Status}");

var textOnly = int.Parse(await Sql("""INSERT INTO "Photos" ("Description", "Author") VALUES ('Old text-only photo', 'legacy') RETURNING "Id" """));
var textOnlyByUser = await OwnerDelete(textOnly, owner);
Check("an old text-only photo has no owner, so no user can delete it (403)", textOnlyByUser.Status == 403 && await PhotoExists(textOnly) == "1", $"{textOnlyByUser.Status}");

Check("after all rejections: the photo, its hashtag link, its upload history and both files are unchanged",
    await PhotoExists(protectedPhoto) == "1" && await Links(protectedPhoto) == "1" && await History(protectedPhoto) == "1"
    && LocalFile(protectedKey) && LocalFile(Thumb(protectedKey)) && DeleteCalls(protectedKey) == 0);

// ---------------------------------------------------------------------------------------------------------
Section("2. The owner deletes their own photo (local storage)");
var mine = await Upload(owner, "Owner photo to delete", "deleteme", "keepme");
var mineKey = await StoredKey(mine);
var hashtagsBefore = await Sql("""SELECT count(*) FROM "Hashtags" WHERE "Name" IN ('deleteme', 'keepme')""");
since = DateTime.UtcNow.AddSeconds(-1);
var deleted = await OwnerDelete(mine, owner);
Check("owner: 204 with an empty body", deleted.Status == 204 && deleted.Body == "", $"{deleted.Status} {deleted.Body}");
Check("the photo row is gone", await PhotoExists(mine) == "0");
Check("its hashtag links are gone", await Links(mine) == "0");
Check("the hashtags themselves stay (other photos may use them)", await Sql("""SELECT count(*) FROM "Hashtags" WHERE "Name" IN ('deleteme', 'keepme')""") == hashtagsBefore);
Check("the original file is deleted", !LocalFile(mineKey));
Check("the thumbnail is deleted", !LocalFile(Thumb(mineKey)));
Check("the deleter was asked exactly once for the original and once for the thumbnail", DeleteCalls(mineKey) == 1 && DeleteCalls(Thumb(mineKey)) == 1);
Check("the upload history of the photo is kept", await History(mine) == "1");
var mineActivity = await Activity(ActivityActions.PhotoDelete, mine, since);
Check("activity: 204, successful, actor User, the owner's ID, target Photo and the photo ID", mineActivity == $"204|true|User|{ownerId}|Photo|{mine}|", mineActivity);
Check("the other photo of the owner is untouched", await PhotoExists(protectedPhoto) == "1" && LocalFile(protectedKey));
var image404 = await Send(HttpMethod.Get, $"/api/photos/{mine}/image", null);
Check("the deleted photo's image is no longer served (404)", image404.Status == 404);
var again = await OwnerDelete(mine, owner);
Check("deleting it again: 404, and no file is deleted again", again.Status == 404 && DeleteCalls(mineKey) == 1, $"{again.Status}");

// ---------------------------------------------------------------------------------------------------------
Section("3. Subscription limits: total capacity is released, today's uploads are not given back");
var free1 = await Upload(freeUser, "Free 1");
await Upload(freeUser, "Free 2");
await Upload(freeUser, "Free 3");
var before = await Usage(freeUser);
Check("FREE before: 3 photos, 3 uploads today, 0 remaining today, 17 remaining in total", before == (3, 3, 17, 0), before.ToString());
var freeDelete = await OwnerDelete(free1, freeUser);
var after = await Usage(freeUser);
Check("FREE delete: 204", freeDelete.Status == 204);
Check("after: 2 photos, 18 remaining in total (capacity released)", after.Uploaded == 2 && after.Remaining == 18, after.ToString());
Check("after: still 3 uploads today and 0 remaining today (no refund)", after.Today == 3 && after.RemainingToday == 0, after.ToString());
using (var form = new MultipartFormDataContent())
{
    var file = new ByteArrayContent(imageBytes); file.Headers.ContentType = new("image/png");
    form.Add(file, "File", "patches.png"); form.Add(new StringContent("Free 4"), "Description");
    var fourth = await Send(HttpMethod.Post, "/api/photos/upload", freeUser, form);
    Check("a fourth upload today is still refused with the daily limit message", fourth.Status >= 400 && fourth.Body.Contains("3 uploads per day"), $"{fourth.Status} {fourth.Body}");
}

// ---------------------------------------------------------------------------------------------------------
Section("4. Files that another photo still uses are kept");
var shared = await Upload(owner, "Photo whose files are shared");
var sharedKey = await StoredKey(shared);
var copy = int.Parse(await Sql("""
    INSERT INTO "Photos" ("Description", "Author", "OwnerId", "UploadedAtUtc", "StoredFilePath", "StoredFormat")
    SELECT 'Second row with the same file', "Author", "OwnerId", "UploadedAtUtc", "StoredFilePath", "StoredFormat" FROM "Photos" WHERE "Id" = @id
    RETURNING "Id"
    """, ("id", shared)));
var sharedDelete = await OwnerDelete(shared, owner);
Check("deleting the first photo: 204", sharedDelete.Status == 204);
Check("the files are kept, because the second photo still uses them", LocalFile(sharedKey) && LocalFile(Thumb(sharedKey)) && DeleteCalls(sharedKey) == 0);
var copyDelete = await OwnerDelete(copy, owner);
Check("deleting the second photo: 204, and now both files are deleted", copyDelete.Status == 204 && !LocalFile(sharedKey) && !LocalFile(Thumb(sharedKey)));

// ---------------------------------------------------------------------------------------------------------
Section("5. Storage failure: the database comes first");
var failing = await Upload(owner, "Photo whose files cannot be deleted");
var failingKey = await StoredKey(failing);
storage.FailDeletes = true;
var failingDelete = await OwnerDelete(failing, owner);
storage.FailDeletes = false;
Check("the storage refuses to delete: the answer is still 204", failingDelete.Status == 204, $"{failingDelete.Status} {failingDelete.Body}");
Check("the photo row is gone (it was deleted and committed first)", await PhotoExists(failing) == "0");
Check("both files were attempted and are left in storage (logged, unreachable through the API)",
    DeleteCalls(failingKey) == 1 && DeleteCalls(Thumb(failingKey)) == 1 && LocalFile(failingKey) && LocalFile(Thumb(failingKey)));
Check("the left files are not served any more (404)", (await Send(HttpMethod.Get, $"/api/photos/{failing}/image", null)).Status == 404);

// ---------------------------------------------------------------------------------------------------------
Section("6. The administrator's delete still works");
var byAdmin = await Upload(owner, "Photo the administrator deletes");
var byAdminKey = await StoredKey(byAdmin);
Check("a normal user on the admin endpoint: 403", (await AdminDelete(byAdmin, other)).Status == 403);
Check("anonymous on the admin endpoint: 401", (await AdminDelete(byAdmin, null)).Status == 401);
since = DateTime.UtcNow.AddSeconds(-1);
var adminDeleted = await AdminDelete(byAdmin, admin);
Check("administrator: 204, the row and both files are gone, the upload history stays", adminDeleted.Status == 204 && await PhotoExists(byAdmin) == "0"
    && !LocalFile(byAdminKey) && !LocalFile(Thumb(byAdminKey)) && await History(byAdmin) == "1", $"{adminDeleted.Status}");
Check("activity: admin.photos.delete 204 by the administrator", (await Activity(ActivityActions.AdminPhotoDelete, byAdmin, since)).StartsWith("204|true|Admin|"));
Check("the administrator can still delete an old text-only photo", (await AdminDelete(textOnly, admin)).Status == 204 && await PhotoExists(textOnly) == "0");
Check("administrator, photo that does not exist: 404", (await AdminDelete(missingId, admin)).Status == 404);
var adminOwn = await Upload(admin, "The administrator's own photo");
Check("an administrator can delete their own photo through the owner endpoint", (await OwnerDelete(adminOwn, admin)).Status == 204);

// ---------------------------------------------------------------------------------------------------------
Section("7. Owner and administrator delete the same photo at the same time");
var concurrentOk = true;
var concurrentDetail = "";
for (var i = 0; i < 5; i++)
{
    var photo = await Upload(owner, $"Concurrent {i}");
    var key = await StoredKey(photo);
    var answers = await Task.WhenAll(OwnerDelete(photo, owner), AdminDelete(photo, admin), OwnerDelete(photo, owner));
    var statuses = answers.Select(a => a.Status).Order().ToArray();
    var ok = statuses.SequenceEqual(new[] { 204, 404, 404 }) && await PhotoExists(photo) == "0" && DeleteCalls(key) == 1 && !LocalFile(key) && !LocalFile(Thumb(key));
    if (!ok) { concurrentOk = false; concurrentDetail += $"[{i}: {string.Join(",", statuses)}, deletes {DeleteCalls(key)}] "; }
}
Check("5 rounds of three simultaneous deletes: exactly one 204 and two 404 each time, no 500, files deleted exactly once", concurrentOk, concurrentDetail);

// ---------------------------------------------------------------------------------------------------------
Section("8. The same rules with S3 storage (real S3PhotoStorage, in-memory fake S3 client)");
storage.Inner = s3Storage;
var s3Photo = await Upload(owner, "Photo in S3", "s3");
var s3Key = await StoredKey(s3Photo);
Check("setup: the upload went to the fake S3 bucket, not to the local folder", fakeS3.Objects.ContainsKey(s3Key) && fakeS3.Objects.ContainsKey(Thumb(s3Key)) && !LocalFile(s3Key));
Check("S3: another user still gets 403 and nothing is deleted", (await OwnerDelete(s3Photo, other)).Status == 403 && fakeS3.Objects.ContainsKey(s3Key));
var s3Delete = await OwnerDelete(s3Photo, owner);
Check("S3: owner 204, the row is gone, the upload history stays", s3Delete.Status == 204 && await PhotoExists(s3Photo) == "0" && await History(s3Photo) == "1");
Check("S3: both objects are deleted with the same flat keys, in the configured bucket",
    !fakeS3.Objects.ContainsKey(s3Key) && !fakeS3.Objects.ContainsKey(Thumb(s3Key))
    && fakeS3.DeleteCalls.Contains($"photoapp-harness-bucket/{s3Key}") && fakeS3.DeleteCalls.Contains($"photoapp-harness-bucket/{Thumb(s3Key)}"));
var s3Failing = await Upload(owner, "S3 photo whose objects cannot be deleted");
var s3FailingKey = await StoredKey(s3Failing);
fakeS3.FailDeletes = true;
var s3FailingDelete = await OwnerDelete(s3Failing, owner);
fakeS3.FailDeletes = false;
Check("S3 failure (the service answers 500): still 204, the row is gone, the objects are left", s3FailingDelete.Status == 204
    && await PhotoExists(s3Failing) == "0" && fakeS3.Objects.ContainsKey(s3FailingKey) && fakeS3.Objects.ContainsKey(Thumb(s3FailingKey)), $"{s3FailingDelete.Status}");
var s3Admin = await Upload(owner, "S3 photo the administrator deletes");
var s3AdminKey = await StoredKey(s3Admin);
Check("S3: the administrator's delete removes both objects too", (await AdminDelete(s3Admin, admin)).Status == 204 && !fakeS3.Objects.ContainsKey(s3AdminKey) && !fakeS3.Objects.ContainsKey(Thumb(s3AdminKey)));
storage.Inner = localStorage;

// ---------------------------------------------------------------------------------------------------------
Section("9. Activity log");
var actions = await Sql("""SELECT string_agg(DISTINCT "Action", ',') FROM "ActivityLogs" WHERE "Action" IN ('photo.delete', 'admin.photos.delete')""");
Check("both delete actions were recorded", actions == "admin.photos.delete,photo.delete", actions);
var leaks = await Sql("""SELECT count(*) FROM "ActivityLogs" WHERE "Action" = 'photo.delete' AND ("Details" ILIKE '%exception%' OR "Details" ILIKE '%uploads%' OR "Details" ILIKE '%.png%' OR "Details" ILIKE '%Bearer%')""");
Check("no exception text, file path, file name or token in the delete activity details", leaks == "0", leaks);
var unknown = await Sql("""SELECT count(*) FROM "ActivityLogs" WHERE "Action" LIKE 'photo.%' AND "Action" NOT IN ('photo.gallery','photo.search','photo.upload','photo.edit','photo.delete','photo.image','photo.thumbnail','photo.download_original','photo.download_processed')""");
Check("only known photo actions were written", unknown == "0");

await api.StopAsync();
Console.WriteLine($"\nRESULT photo-delete-harness: {pass} passed, {fail} failed");
return fail == 0 ? 0 : 1;

// TEST-ONLY: passes reads, writes and deletes to the selected storage (local or S3), records every delete call,
// and can refuse deletes the way a storage failure would.
class SwitchableStorage : IPhotoStorage
{
    public IPhotoStorage Inner = null!;
    public volatile bool FailDeletes;
    public readonly ConcurrentQueue<string> Deleted = new();

    public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default) => Inner.OpenReadAsync(key, cancellationToken);

    public Task SaveAsync(string key, Stream content, string contentType, CancellationToken cancellationToken = default) => Inner.SaveAsync(key, content, contentType, cancellationToken);

    public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        Deleted.Enqueue(key);
        if (FailDeletes) throw new PhotoStorageException("harness: the storage refused to delete");
        await Inner.DeleteAsync(key, cancellationToken);
    }
}

// TEST-ONLY: an S3 client that keeps objects in memory. Nothing is sent over the network (the address is unused).
class FakeS3() : AmazonS3Client(new BasicAWSCredentials("FakeKeyId0001", "Fake-Secret-0001"),
    new AmazonS3Config { ServiceURL = "http://127.0.0.1:9", ForcePathStyle = true, AuthenticationRegion = "us-east-1", MaxErrorRetry = 0, IgnoreConfiguredEndpointUrls = true })
{
    public readonly ConcurrentDictionary<string, byte[]> Objects = new();
    public readonly ConcurrentQueue<string> DeleteCalls = new();
    public volatile bool FailDeletes;

    public override async Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request, CancellationToken cancellationToken = default)
    {
        using var buffer = new MemoryStream();
        await request.InputStream.CopyToAsync(buffer, cancellationToken);
        if (request.IfNoneMatch == "*" && !Objects.TryAdd(request.Key, buffer.ToArray()))
        {
            throw new AmazonS3Exception("exists", ErrorType.Sender, "PreconditionFailed", "REQ-1", HttpStatusCode.PreconditionFailed);
        }
        return new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK };
    }

    public override Task<DeleteObjectResponse> DeleteObjectAsync(DeleteObjectRequest request, CancellationToken cancellationToken = default)
    {
        DeleteCalls.Enqueue($"{request.BucketName}/{request.Key}");
        if (FailDeletes)
        {
            throw new AmazonS3Exception("harness: injected S3 failure", ErrorType.Receiver, "InternalError", "REQ-2", HttpStatusCode.InternalServerError);
        }
        Objects.TryRemove(request.Key, out _);
        return Task.FromResult(new DeleteObjectResponse { HttpStatusCode = HttpStatusCode.NoContent });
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

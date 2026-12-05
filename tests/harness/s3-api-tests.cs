#:sdk Microsoft.NET.Sdk.Web
#:project ../../backend/PhotoApp.Api/PhotoApp.Api.csproj
#:property NoWarn=NU1903
#:property PublishAot=false

// Step 9B.4 (S3 session cookie section added in the S3 test phase): the REAL application (tests/output/api-build, real Program.cs) with Storage:Provider=S3, against the
// DISPOSABLE database (127.0.0.1:5435, photoapp_regression_test) and the DISPOSABLE S3-compatible test service
// (127.0.0.1:5436, bucket photoapp-regression-test, synthetic credentials of this run). Every API process is started
// by this harness on 127.0.0.1 with a free port, in the Production environment (no user secrets, no .env), with
// every AWS_* variable removed, and stopped by it.
//   Upload, gallery image, thumbnail and its fallback, original and processed download, admin deletion, shared-file
//   protection, subscription limits and history, authorization, activity logging, missing objects, and failure
//   handling with a second API process whose S3 endpoint is down and a third whose bucket does not exist.
// Started by tests/scripts/run-tests.sh (suite "s3-api-harness") after a fresh database for this suite.
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Amazon.S3;
using Amazon.S3.Model;
using Npgsql;
using PhotoApp.Api.Activity;
using PhotoApp.Api.Photos;

string cs, work, apiDll, images;
S3Target target;
try
{
    (cs, work, apiDll, images, target) = await Guard.VerifyAsync();
    AwsIsolation.Apply(work);
}
catch (HarnessGuardException error)
{
    Console.WriteLine($"REFUSED: {error.Message}");
    return 2;
}

int pass = 0, fail = 0;
void Check(string name, bool ok, string detail = "") { if (ok) pass++; else fail++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(!ok && detail != "" ? "  -> " + detail : "")}"); }

async Task<string> Sql(string query)
{
    await using var connection = new NpgsqlConnection(cs);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(query, connection);
    return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
}

var settings = new S3StorageCreator.Settings(target.Bucket, "us-east-1", new Uri(target.Endpoint), true, target.AccessKey, target.SecretKey);
using var raw = S3StorageCreator.CreateClient(settings);
async Task<List<string>> Keys()
{
    var listed = await raw.ListObjectsV2Async(new ListObjectsV2Request { BucketName = target.Bucket });
    return (listed.S3Objects ?? []).Select(o => o.Key).Where(k => k != S3Target.MarkerKey).Order().ToList();
}
async Task<byte[]?> ObjectBytes(string key)
{
    try
    {
        using var response = await raw.GetObjectAsync(target.Bucket, key);
        var copy = new MemoryStream(); await response.ResponseStream.CopyToAsync(copy); return copy.ToArray();
    }
    catch (AmazonS3Exception e) when (e.ErrorCode == "NoSuchKey") { return null; }
}

// Identity of the bucket: this run's marker, and nothing else in it yet.
using (var markerResponse = await raw.GetObjectAsync(target.Bucket, S3Target.MarkerKey))
using (var markerReader = new StreamReader(markerResponse.ResponseStream))
{
    if ((await markerReader.ReadToEndAsync()).Trim() != target.RunId) { Console.WriteLine("REFUSED: the bucket's marker does not belong to this test run"); return 2; }
}
if ((await Keys()).Count != 0) { Console.WriteLine("REFUSED: the test bucket is not fresh (objects other than the marker exist)"); return 2; }
Check("the test bucket belongs to this run (marker) and holds no other object", true);

// The files of the seeded photos 2-6 (5 and 6 deliberately have no thumbnail), as objects with the existing keys.
var fixtures = new Dictionary<string, string>
{
    ["seed-2.png"] = "patches.png", ["seed-3.jpg"] = "patches.jpg", ["seed-4.bmp"] = "patches.bmp", ["seed-5.png"] = "patches.png", ["seed-6.jpg"] = "patches.jpg",
    ["seed-2_thumb.jpg"] = "patches.jpg", ["seed-3_thumb.jpg"] = "patches.jpg", ["seed-4_thumb.jpg"] = "patches.jpg",
};
foreach (var (key, file) in fixtures)
{
    await raw.PutObjectAsync(new PutObjectRequest { BucketName = target.Bucket, Key = key, FilePath = Path.Combine(images, file), IfNoneMatch = "*" });
}
Check("the seeded photos' files were stored under their existing keys (StoredFilePath values unchanged)", (await Keys()).SequenceEqual(fixtures.Keys.Order()));
byte[] Fixture(string key) => File.ReadAllBytes(Path.Combine(images, fixtures[key]));

// ---------------------------------------------------------------------------------------------------------------------
var processes = new List<ApiProcess>();
async Task<ApiProcess> StartApi(string name, string bucket, string endpoint)
{
    var folder = Path.Combine(work, "api-" + name);
    Directory.CreateDirectory(Path.Combine(folder, "upload-temp"));
    var env = new Dictionary<string, string>
    {
        ["ASPNETCORE_ENVIRONMENT"] = "Production", ["ConnectionStrings__PhotoApp"] = cs, ["ExternalAuth__Enabled"] = "false",
        ["POSTGRES_DB"] = "guard_not_real", ["POSTGRES_USER"] = "guard_not_real", ["POSTGRES_PASSWORD"] = "guard_not_real",
        ["Storage__Provider"] = "S3", ["Storage__S3__BucketName"] = bucket, ["Storage__S3__Region"] = "us-east-1",
        ["Storage__S3__ServiceUrl"] = endpoint, ["Storage__S3__ForcePathStyle"] = "true",
        ["Storage__S3__AccessKeyId"] = target.AccessKey, ["Storage__S3__SecretAccessKey"] = target.SecretKey,
        // Local storage is NOT selected; this folder must never be created (no silent fallback to Local).
        ["PhotoStorage__RootPath"] = Path.Combine(folder, "local-uploads-must-not-exist"),
        ["PhotoUpload__TempPath"] = Path.Combine(folder, "upload-temp"),
        ["AWS_CONFIG_FILE"] = Path.Combine(work, "no-aws-config"), ["AWS_SHARED_CREDENTIALS_FILE"] = Path.Combine(work, "no-aws-credentials"),
        ["AWS_EC2_METADATA_DISABLED"] = "true",
    };
    var api = await ApiProcess.StartAsync(apiDll, folder, env);
    processes.Add(api);
    return api;
}

var main = await StartApi("main", target.Bucket, target.Endpoint);
Check("API with S3: started, listening only on 127.0.0.1", main.BaseAddress?.Host == "127.0.0.1", main.Output.Length > 400 ? main.Output[^400..] : main.Output);
Check("API with S3: logged 'Photo storage provider: S3' and 'S3 storage endpoint: custom endpoint on this computer (HTTP)'",
    main.Output.Contains("Photo storage provider: S3") && main.Output.Contains("S3 storage endpoint: custom endpoint on this computer (HTTP)"));
if (main.BaseAddress is null) { foreach (var p in processes) p.Dispose(); Console.WriteLine($"\n{pass} passed, {fail} failed"); return 1; }
using var http = new HttpClient { BaseAddress = main.BaseAddress, Timeout = TimeSpan.FromSeconds(120) };

var activityMark = long.Parse(await Sql("""SELECT coalesce(max("Id"),0) FROM "ActivityLogs" """));
async Task<string> LastActivity(string action, string? target = null)
{
    for (var i = 0; i < 50; i++)
    {
        var row = await Sql($"""
            SELECT "StatusCode" || '|' || "IsSuccessful" || '|' || coalesce("Details",'') FROM "ActivityLogs"
            WHERE "Action"='{action}' {(target is null ? "" : $"AND \"TargetId\"='{target}'")} AND "Id" > {activityMark} ORDER BY "Id" DESC LIMIT 1
            """);
        if (row != "") return row;
        await Task.Delay(100);
    }
    return "";
}
async Task<(int Status, byte[] Body, HttpResponseMessage Response)> Get(HttpClient client, string url, string? token = null)
{
    var request = new HttpRequestMessage(HttpMethod.Get, url);
    if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    var response = await client.SendAsync(request);
    return ((int)response.StatusCode, await response.Content.ReadAsByteArrayAsync(), response);
}
string Type(HttpResponseMessage r) => r.Content.Headers.ContentType?.MediaType ?? "";

// --- existing photographs: gallery image, thumbnail, fallback, downloads
var img = await Get(http, "/api/photos/2/image");
Check("gallery image of an existing photo: 200, image/png, the stored object's bytes exactly", img.Status == 200 && Type(img.Response) == "image/png" && img.Body.AsSpan().SequenceEqual(Fixture("seed-2.png")), $"{img.Status}");
Check("image: nosniff, shown inline (no Content-Disposition)", img.Response.Headers.TryGetValues("X-Content-Type-Options", out var ns) && ns.Single() == "nosniff" && img.Response.Content.Headers.ContentDisposition is null);
// Streaming evidence from the headers AS SENT: a separate request read with ResponseHeadersRead, headers inspected
// before the body is read (HttpClient's ContentLength property is not used: once a body is buffered it reports the
// buffered length, which is what the earlier version of this check measured by mistake).
using (var streamedRequest = new HttpRequestMessage(HttpMethod.Get, "/api/photos/2/image"))
using (var streamed = await http.SendAsync(streamedRequest, HttpCompletionOption.ResponseHeadersRead))
{
    var wireLength = streamed.Content.Headers.NonValidated.TryGetValues("Content-Length", out var lengthValues) ? string.Join(",", lengthValues) : null;
    var transfer = streamed.Headers.NonValidated.TryGetValues("Transfer-Encoding", out var transferValues) ? string.Join(",", transferValues) : null;
    var streamedType = streamed.Content.Headers.NonValidated.TryGetValues("Content-Type", out var typeValues) ? string.Join(",", typeValues) : null;
    var received = new MemoryStream();
    await using (var body = await streamed.Content.ReadAsStreamAsync()) { await body.CopyToAsync(received); }
    var stored = Fixture("seed-2.png");
    Console.WriteLine($"INFO  image response as sent: status {(int)streamed.StatusCode}, Content-Length {wireLength ?? "absent"}, Transfer-Encoding {transfer ?? "absent"}, Content-Type {streamedType}, body bytes received {received.Length}, stored object bytes {stored.Length}");
    Check("image: streamed from S3 - no Content-Length header was sent and the body came chunked (the documented difference to Local files)",
        wireLength is null && transfer is not null && transfer.Contains("chunked", StringComparison.OrdinalIgnoreCase), $"Content-Length {wireLength ?? "absent"}, Transfer-Encoding {transfer ?? "absent"}");
    Check("image: integrity - the streamed body is exactly the stored object (same length and bytes), Content-Type image/png",
        received.ToArray().AsSpan().SequenceEqual(stored) && streamedType == "image/png" && (wireLength is null || wireLength == received.Length.ToString()));
}
Check("image: activity logged as 200", (await LastActivity(ActivityActions.PhotoImage, "2")).StartsWith("200|true"));
var thumb = await Get(http, "/api/photos/3/thumbnail");
Check("thumbnail: 200 image/jpeg, exactly the object seed-3_thumb.jpg (thumbnail naming unchanged)", thumb.Status == 200 && Type(thumb.Response) == "image/jpeg" && thumb.Body.AsSpan().SequenceEqual(Fixture("seed-3_thumb.jpg")));
var fallback = await Get(http, "/api/photos/5/thumbnail");
Check("thumbnail missing (photo 5): falls back to the full image from S3, 200 image/png", fallback.Status == 200 && Type(fallback.Response) == "image/png" && fallback.Body.AsSpan().SequenceEqual(Fixture("seed-5.png")));
Check("thumbnail fallback: activity details unchanged", (await LastActivity(ActivityActions.PhotoThumbnail, "5")) == "200|true|No thumbnail file, the full image was sent instead");
Check("legacy text-only photo 1: image and thumbnail 404", (await Get(http, "/api/photos/1/image")).Status == 404 && (await Get(http, "/api/photos/1/thumbnail")).Status == 404);
var dl = await Get(http, "/api/photos/2/download");
Check("original download: 200, attachment 'seed-two.png', byte-identical",
    dl.Status == 200 && dl.Response.Content.Headers.ContentDisposition is { DispositionType: "attachment" } cd && (cd.FileName ?? "").Trim('"') == "seed-two.png" && dl.Body.AsSpan().SequenceEqual(Fixture("seed-2.png")), $"{dl.Status}");
var dlBmp = await Get(http, "/api/photos/4/download");
Check("original BMP download: image/bmp, byte-identical", dlBmp.Status == 200 && Type(dlBmp.Response) == "image/bmp" && dlBmp.Body.AsSpan().SequenceEqual(Fixture("seed-4.bmp")));
var processed = await Get(http, "/api/photos/2/download/processed?width=150&format=jpg");
Check("processed download from an S3 stream: 200 image/jpeg, a real 150x30 JPG", processed.Status == 200 && Type(processed.Response) == "image/jpeg" && new ImageMagick.MagickImageInfo(processed.Body) is { Width: 150, Height: 30 }, $"{processed.Status}");
var processedBmp = await Get(http, "/api/photos/4/download/processed?width=60&sepia=true&blur=true&format=png");
Check("processed download with filters from a BMP object: 200 image/png", processedBmp.Status == 200 && Type(processedBmp.Response) == "image/png" && new ImageMagick.MagickImageInfo(processedBmp.Body).Width == 60);

// --- users
// client: the API process that registers and signs in the user. A token is only valid for the API process that issued
// it (each harness process has its own content root, so its own Data Protection keys), so a user for a second API
// process is created through that process.
async Task<(string Id, string Token)> NewUser(string name, string package, bool admin = false, HttpClient? client = null)
{
    client ??= http;
    var email = $"{name}@s3-test.local";
    var register = await client.PostAsJsonAsync("/api/auth/register", new { email, password = "S3-Harness-1", package = "FREE" });
    var id = await Sql($"""SELECT "Id" FROM "AspNetUsers" WHERE "NormalizedEmail"='{email.ToUpperInvariant()}'""");
    await Sql($"""UPDATE "AspNetUsers" SET "CurrentPackage"='{package}', "PendingPackage"=NULL WHERE "Id"='{id}'""");
    if (admin) await Sql($"""INSERT INTO "AspNetUserRoles" ("UserId","RoleId") SELECT '{id}', "Id" FROM "AspNetRoles" WHERE "Name"='Admin'""");
    var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password = "S3-Harness-1" });
    var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
    Check($"test user {name} ({package}{(admin ? ", Admin" : "")}) registered and signed in", register.IsSuccessStatusCode && id != "" && token.Length > 0, $"{(int)register.StatusCode}");
    return (id, token);
}
var imageBytes = File.ReadAllBytes(Path.Combine(images, "patches.png"));
HttpRequestMessage UploadRequest(string? token, string description = "s3 upload", string? format = null)
{
    var form = new MultipartFormDataContent();
    var file = new ByteArrayContent(imageBytes);
    file.Headers.ContentType = new("image/png");
    form.Add(file, "File", "patches.png");
    form.Add(new StringContent(description), "Description");
    form.Add(new StringContent("#s3test"), "Hashtags");
    if (format is not null) form.Add(new StringContent(format), "Format");
    var request = new HttpRequestMessage(HttpMethod.Post, "/api/photos/upload") { Content = form };
    if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    return request;
}
async Task<string> Count(string table, string column, string id) => await Sql($"""SELECT count(*) FROM "{table}" WHERE "{column}"='{id}'""");

var gold = await NewUser("s3-gold", "GOLD");
var admin = await NewUser("s3-admin", "GOLD", admin: true);
var free = await NewUser("s3-free", "FREE");

// --- authorization: no token, no upload, nothing stored
var keysBefore = await Keys();
var anonymous = await http.SendAsync(UploadRequest(null));
Check("upload without signing in: 401, and nothing was stored in S3", (int)anonymous.StatusCode == 401 && (await Keys()).SequenceEqual(keysBefore), $"{(int)anonymous.StatusCode}");

// --- upload
var up = await http.SendAsync(UploadRequest(gold.Token, format: "JPG"));
var upJson = up.IsSuccessStatusCode ? await up.Content.ReadFromJsonAsync<JsonElement>() : default;
var upId = up.IsSuccessStatusCode ? upJson.GetProperty("id").GetInt32() : 0;
var upKey = await Sql($"""SELECT coalesce("StoredFilePath",'') FROM "Photos" WHERE "Id"={upId}""");
Check("upload: 201, a new flat random key ending in .jpg", (int)up.StatusCode == 201 && Regex.IsMatch(upKey, "^[0-9a-f]{32}\\.jpg$"), $"{(int)up.StatusCode} {upKey}");
var storedImage = await ObjectBytes(upKey);
var storedThumb = await ObjectBytes(PhotoFileNames.ThumbnailKey(upKey));
Check("upload: the image and its thumbnail (<key>_thumb.jpg) are objects in the test bucket, nothing in a local folder",
    storedImage is { Length: > 0 } && storedThumb is { Length: > 0 } && !Directory.Exists(Path.Combine(work, "api-main", "local-uploads-must-not-exist")));
var headImage = await raw.GetObjectMetadataAsync(target.Bucket, upKey);
var headThumb = await raw.GetObjectMetadataAsync(target.Bucket, PhotoFileNames.ThumbnailKey(upKey));
Check("upload: the objects have the right content types (image/jpeg) and the size recorded in the database",
    headImage.Headers.ContentType == "image/jpeg" && headThumb.Headers.ContentType == "image/jpeg"
    && await Sql($"""SELECT "StoredFileSizeBytes" FROM "Photos" WHERE "Id"={upId}""") == storedImage!.Length.ToString());
Check("upload: one upload history row and activity 201 'Stored as JPG'",
    await Count("UploadHistories", "UserId", gold.Id) == "1" && (await LastActivity(ActivityActions.PhotoUpload, upId.ToString())).StartsWith("201|true|Stored as JPG"));
Check("uploaded photo: the image endpoint returns exactly the stored object", (await Get(http, $"/api/photos/{upId}/image")).Body.AsSpan().SequenceEqual(storedImage!));
Check("uploaded photo: the thumbnail endpoint returns exactly the thumbnail object", (await Get(http, $"/api/photos/{upId}/thumbnail")).Body.AsSpan().SequenceEqual(storedThumb!));
Check("no temporary upload file is left", !Directory.EnumerateFileSystemEntries(Path.Combine(work, "api-main", "upload-temp")).Any());

// --- subscription limits: the FREE package allows 3 uploads per day; the 4th is refused before anything is stored
var freeResults = new List<int>();
for (var i = 0; i < 3; i++) freeResults.Add((int)(await http.SendAsync(UploadRequest(free.Token, $"free {i}"))).StatusCode);
var keysAtLimit = await Keys();
var overLimit = await http.SendAsync(UploadRequest(free.Token, "free over the limit"));
Check("FREE package: three uploads succeed (201)", freeResults.All(s => s == 201), string.Join(",", freeResults));
Check("FREE package: the 4th upload of the day is 403, and nothing was stored in S3", (int)overLimit.StatusCode == 403 && (await Keys()).SequenceEqual(keysAtLimit), $"{(int)overLimit.StatusCode}");
Check("FREE package: three photos and three upload history rows", await Count("Photos", "OwnerId", free.Id) == "3" && await Count("UploadHistories", "UserId", free.Id) == "3");

// --- admin deletion and shared-file protection
var victim = await http.SendAsync(UploadRequest(gold.Token, "to be deleted"));
var victimId = (await victim.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
var victimKey = await Sql($"""SELECT "StoredFilePath" FROM "Photos" WHERE "Id"={victimId}""");
var notAdmin = await http.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/admin/photos/{victimId}") { Headers = { Authorization = new("Bearer", gold.Token) } });
Check("admin deletion by a non-admin: 403, both objects are still there", (int)notAdmin.StatusCode == 403 && await ObjectBytes(victimKey) is not null && await ObjectBytes(PhotoFileNames.ThumbnailKey(victimKey)) is not null);
var deleted = await http.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/admin/photos/{victimId}") { Headers = { Authorization = new("Bearer", admin.Token) } });
Check("admin deletion: 204, the photo row is gone, the image and thumbnail objects are deleted from S3",
    (int)deleted.StatusCode == 204 && await Sql($"""SELECT count(*) FROM "Photos" WHERE "Id"={victimId}""") == "0"
    && await ObjectBytes(victimKey) is null && await ObjectBytes(PhotoFileNames.ThumbnailKey(victimKey)) is null, $"{(int)deleted.StatusCode}");
Check("admin deletion: the upload history row stays (it still counts for the daily limit), activity 204",
    await Sql($"""SELECT count(*) FROM "UploadHistories" WHERE "PhotoId"={victimId}""") == "1" && (await LastActivity(ActivityActions.AdminPhotoDelete, victimId.ToString())).StartsWith("204|true"));
Check("admin deletion: the other photos' objects are untouched", await ObjectBytes(upKey) is not null && await ObjectBytes("seed-2.png") is not null);

// --- owner deletion (DELETE /api/photos/{id}): the same shared delete service, against the real S3 test service
var own = await http.SendAsync(UploadRequest(gold.Token, "deleted by its owner"));
var ownId = (await own.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
var ownKey = await Sql($"""SELECT "StoredFilePath" FROM "Photos" WHERE "Id"={ownId}""");
var notOwner = await http.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/photos/{ownId}") { Headers = { Authorization = new("Bearer", free.Token) } });
Check("owner deletion by another user: 403, the row and both objects are still there", (int)notOwner.StatusCode == 403
    && await Sql($"""SELECT count(*) FROM "Photos" WHERE "Id"={ownId}""") == "1" && await ObjectBytes(ownKey) is not null && await ObjectBytes(PhotoFileNames.ThumbnailKey(ownKey)) is not null, $"{(int)notOwner.StatusCode}");
var anonymousDelete = await http.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/photos/{ownId}"));
Check("owner deletion without login: 401, both objects are still there", (int)anonymousDelete.StatusCode == 401 && await ObjectBytes(ownKey) is not null);
var ownDeleted = await http.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/photos/{ownId}") { Headers = { Authorization = new("Bearer", gold.Token) } });
Check("owner deletion: 204, the row is gone, the image and thumbnail objects are deleted from S3",
    (int)ownDeleted.StatusCode == 204 && await Sql($"""SELECT count(*) FROM "Photos" WHERE "Id"={ownId}""") == "0"
    && await ObjectBytes(ownKey) is null && await ObjectBytes(PhotoFileNames.ThumbnailKey(ownKey)) is null, $"{(int)ownDeleted.StatusCode}");
Check("owner deletion: the upload history row stays, activity photo.delete 204",
    await Sql($"""SELECT count(*) FROM "UploadHistories" WHERE "PhotoId"={ownId}""") == "1" && (await LastActivity(ActivityActions.PhotoDelete, ownId.ToString())).StartsWith("204|true"));
Check("owner deletion: the other photos' objects are untouched", await ObjectBytes(upKey) is not null && await ObjectBytes("seed-2.png") is not null);

var shared = await http.SendAsync(UploadRequest(gold.Token, "shared file"));
var sharedId = (await shared.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
var sharedKey = await Sql($"""SELECT "StoredFilePath" FROM "Photos" WHERE "Id"={sharedId}""");
var twinId = await Sql($"""
    INSERT INTO "Photos" ("Description","Author","OwnerId","UploadedAtUtc","OriginalFileName","OriginalFormat","OriginalFileSizeBytes","StoredFilePath","StoredFormat","StoredFileSizeBytes","Width","Height")
    SELECT 'twin', "Author", "OwnerId", "UploadedAtUtc", "OriginalFileName", "OriginalFormat", "OriginalFileSizeBytes", "StoredFilePath", "StoredFormat", "StoredFileSizeBytes", "Width", "Height"
    FROM "Photos" WHERE "Id"={sharedId} RETURNING "Id"
    """);
var sharedDelete = await http.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/admin/photos/{sharedId}") { Headers = { Authorization = new("Bearer", admin.Token) } });
Check("shared-file protection: deleting a photo whose key another photo still uses -> 204, and BOTH objects are kept",
    (int)sharedDelete.StatusCode == 204 && await ObjectBytes(sharedKey) is not null && await ObjectBytes(PhotoFileNames.ThumbnailKey(sharedKey)) is not null);
Check("shared-file protection: the remaining photo still serves its image", (await Get(http, $"/api/photos/{twinId}/image")).Status == 200);
var twinDelete = await http.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/admin/photos/{twinId}") { Headers = { Authorization = new("Bearer", admin.Token) } });
Check("... deleting the last photo that uses the key removes both objects", (int)twinDelete.StatusCode == 204 && await ObjectBytes(sharedKey) is null && await ObjectBytes(PhotoFileNames.ThumbnailKey(sharedKey)) is null);

// --- S3 (session cookie): the same storage operations with the BROWSER SESSION COOKIE instead of a bearer token.
// This API runs as Production, so the cookie is Secure; this HTTP test client therefore sends it by hand (its own
// client without a cookie store). The real browser check (Development, http://localhost) is separate.
const string FrontendOriginValue = "http://localhost:5173";
using var cookieHttp = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = main.BaseAddress, Timeout = TimeSpan.FromSeconds(120) };
string SessionCookieOf(HttpResponseMessage response) =>
    response.Headers.TryGetValues("Set-Cookie", out var values) ? values.FirstOrDefault(c => c.StartsWith("PhotoApp.Session=")) ?? "" : "";
async Task<string> CookieLogin(string email, HttpClient client)
{
    var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login?useCookies=true") { Content = JsonContent.Create(new { email, password = "S3-Harness-1" }) };
    request.Headers.Add("Origin", FrontendOriginValue);
    var response = await client.SendAsync(request);
    var header = SessionCookieOf(response);
    return (int)response.StatusCode == 204 && header != "" ? header.Split(';')[0] : "";
}
HttpRequestMessage WithSession(HttpRequestMessage request, string cookie, bool origin = true)
{
    request.Headers.Add("Cookie", cookie);
    if (origin) request.Headers.Add("Origin", FrontendOriginValue);
    return request;
}
HttpRequestMessage CookieUpload(string cookie, bool origin = true, string description = "cookie upload") => WithSession(UploadRequest(null, description), cookie, origin);
async Task<string> Refused(HttpResponseMessage r) => (int)r.StatusCode == 403 ? await r.Content.ReadAsStringAsync() : $"status {(int)r.StatusCode}";
const string RefusedText = "This request must come from the PhotoApp website.";

var cookieUser = await NewUser("s3-cookie", "GOLD");
var cookieOther = await NewUser("s3-cookie-other", "GOLD");
var cookieAdmin = await NewUser("s3-cookie-admin", "GOLD", admin: true);
var cookieFree = await NewUser("s3-cookie-free", "FREE");

var noOriginLogin = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login?useCookies=true") { Content = JsonContent.Create(new { email = "s3-cookie@s3-test.local", password = "S3-Harness-1" }) };
var noOriginLoginResponse = await cookieHttp.SendAsync(noOriginLogin);
Check("cookie: login ?useCookies=true without Origin -> 403, no session cookie", (int)noOriginLoginResponse.StatusCode == 403 && SessionCookieOf(noOriginLoginResponse) == "");
var loginRequest = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login?useCookies=true") { Content = JsonContent.Create(new { email = "s3-cookie@s3-test.local", password = "S3-Harness-1" }) };
loginRequest.Headers.Add("Origin", FrontendOriginValue);
var loginResponse = await cookieHttp.SendAsync(loginRequest);
var loginHeader = SessionCookieOf(loginResponse).ToLowerInvariant();
var loginBody = await loginResponse.Content.ReadAsStringAsync();
Check("cookie: login from the frontend origin -> 204, empty body (no token), Secure + HttpOnly + SameSite=Strict + path=/ (Production)",
    (int)loginResponse.StatusCode == 204 && loginBody == "" && loginHeader.Contains("secure") && loginHeader.Contains("httponly")
    && loginHeader.Contains("samesite=strict") && loginHeader.Contains("path=/") && !loginHeader.Contains("domain=") && !loginHeader.Contains("expires="), $"{(int)loginResponse.StatusCode}");
var userCookie = SessionCookieOf(loginResponse).Split(';')[0];
var otherCookie = await CookieLogin("s3-cookie-other@s3-test.local", cookieHttp);
var adminCookie = await CookieLogin("s3-cookie-admin@s3-test.local", cookieHttp);
var freeCookie = await CookieLogin("s3-cookie-free@s3-test.local", cookieHttp);
Check("cookie: three more users signed in with the session cookie", otherCookie != "" && adminCookie != "" && freeCookie != "");
Check("cookie: auth.login activity says 'Browser session'", (await Sql($"""SELECT coalesce("Details",'') FROM "ActivityLogs" WHERE "Action"='{ActivityActions.AuthLogin}' AND "UserId"='{cookieUser.Id}' ORDER BY "Id" DESC LIMIT 1""")).Contains("Browser session")
    || (await LastActivity(ActivityActions.AuthLogin)).Contains("Browser session"));

// Refused change requests: nothing in S3, no row, no history (no quota used).
var keysBeforeCsrf = await Keys();
var csrfUpload = await cookieHttp.SendAsync(CookieUpload(userCookie, origin: false));
Check("cookie: upload without Origin -> 403 (CSRF guard), nothing stored, no row, no upload history",
    await Refused(csrfUpload) == RefusedText && (await Keys()).SequenceEqual(keysBeforeCsrf)
    && await Count("Photos", "OwnerId", cookieUser.Id) == "0" && await Count("UploadHistories", "UserId", cookieUser.Id) == "0", await Refused(csrfUpload));
var evilUpload = WithSession(UploadRequest(null), userCookie, origin: false);
evilUpload.Headers.Add("Origin", "http://evil.example");
Check("cookie: upload from another site -> 403, nothing stored", await Refused(await cookieHttp.SendAsync(evilUpload)) == RefusedText && (await Keys()).SequenceEqual(keysBeforeCsrf));
var invalidBearerUpload = CookieUpload(userCookie);
invalidBearerUpload.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-valid-token");
var invalidBearerResponse = await cookieHttp.SendAsync(invalidBearerUpload);
Check("cookie: upload with a valid cookie + an invalid bearer token -> 401 (no fallback to the cookie), nothing stored",
    (int)invalidBearerResponse.StatusCode == 401 && (await Keys()).SequenceEqual(keysBeforeCsrf), $"{(int)invalidBearerResponse.StatusCode}");
var tamperedUpload = await cookieHttp.SendAsync(CookieUpload(userCookie[..^4] + "AAAA"));
Check("cookie: upload with a tampered session cookie -> 401, nothing stored", (int)tamperedUpload.StatusCode == 401 && (await Keys()).SequenceEqual(keysBeforeCsrf), $"{(int)tamperedUpload.StatusCode}");

// Upload with the cookie.
var cookieUp = await cookieHttp.SendAsync(CookieUpload(userCookie, description: "uploaded with the session cookie"));
var cookieUpId = cookieUp.IsSuccessStatusCode ? (await cookieUp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32() : 0;
var cookieKey = await Sql($"""SELECT coalesce("StoredFilePath",'') FROM "Photos" WHERE "Id"={cookieUpId}""");
var cookieImage = await ObjectBytes(cookieKey);
Check("cookie: upload with Origin -> 201; image and thumbnail objects in the test bucket; owner is the cookie's user",
    (int)cookieUp.StatusCode == 201 && cookieImage is { Length: > 0 } && await ObjectBytes(PhotoFileNames.ThumbnailKey(cookieKey)) is { Length: > 0 }
    && await Sql($"""SELECT "OwnerId" FROM "Photos" WHERE "Id"={cookieUpId}""") == cookieUser.Id, $"{(int)cookieUp.StatusCode}");
Check("cookie: one upload history row; activity photo.upload 201 by the cookie's user",
    await Count("UploadHistories", "UserId", cookieUser.Id) == "1"
    && await SqlWhenEqual($"""SELECT "StatusCode" || '|' || "ActorRole" FROM "ActivityLogs" WHERE "Action"='{ActivityActions.PhotoUpload}' AND "UserId"='{cookieUser.Id}' ORDER BY "Id" DESC LIMIT 1""", "201|User") == "201|User");

// Gallery, search and downloads.
bool OwnsIn(JsonElement list, int id) => list.EnumerateArray().Any(p => p.GetProperty("id").GetInt32() == id && p.GetProperty("isOwner").GetBoolean());
var galleryWithCookie = await (await cookieHttp.SendAsync(WithSession(new HttpRequestMessage(HttpMethod.Get, "/api/photos"), userCookie, origin: false))).Content.ReadFromJsonAsync<JsonElement>();
var galleryAnonymous = await http.GetFromJsonAsync<JsonElement>("/api/photos");
Check("cookie: gallery (GET, no Origin needed) marks the photo as own; anonymously it is not own",
    OwnsIn(galleryWithCookie, cookieUpId) && !OwnsIn(galleryAnonymous, cookieUpId) && galleryAnonymous.EnumerateArray().Any(p => p.GetProperty("id").GetInt32() == cookieUpId));
var searchWithCookie = await (await cookieHttp.SendAsync(WithSession(new HttpRequestMessage(HttpMethod.Get, "/api/photos/search?hashtag=s3test&pageSize=50"), userCookie, origin: false))).Content.ReadFromJsonAsync<JsonElement>();
Check("cookie: search finds the photo as own", OwnsIn(searchWithCookie.GetProperty("items"), cookieUpId));
var cookieDl = await cookieHttp.SendAsync(WithSession(new HttpRequestMessage(HttpMethod.Get, $"/api/photos/{cookieUpId}/download"), userCookie, origin: false));
Check("cookie: original download returns exactly the stored object", (int)cookieDl.StatusCode == 200 && (await cookieDl.Content.ReadAsByteArrayAsync()).AsSpan().SequenceEqual(cookieImage!));
var cookieProcessed = await cookieHttp.SendAsync(WithSession(new HttpRequestMessage(HttpMethod.Get, $"/api/photos/{cookieUpId}/download/processed?width=40&format=PNG&sepia=true"), userCookie, origin: false));
Check("cookie: processed download -> 200 image/png", (int)cookieProcessed.StatusCode == 200 && Type(cookieProcessed) == "image/png");
// Activity rows are written asynchronously after the answer: wait for them like LastActivity does.
async Task<string> SqlWhenEqual(string query, string expected)
{
    var value = "";
    for (var i = 0; i < 50 && (value = await Sql(query)) != expected; i++) await Task.Delay(100);
    return value;
}
Check("cookie: download activity is recorded for the cookie's user",
    await SqlWhenEqual($"""SELECT count(*) FROM "ActivityLogs" WHERE "Action" IN ('{ActivityActions.PhotoDownloadOriginal}','{ActivityActions.PhotoDownloadProcessed}') AND "UserId"='{cookieUser.Id}' AND "StatusCode"=200""", "2") == "2");

// Owner editing.
HttpRequestMessage EditRequest(string description) => new(HttpMethod.Put, $"/api/photos/{cookieUpId}") { Content = JsonContent.Create(new { description, hashtags = new[] { "s3test" } }) };
var csrfEdit = await cookieHttp.SendAsync(WithSession(EditRequest("changed by another site"), userCookie, origin: false));
Check("cookie: owner edit without Origin -> 403, description unchanged",
    await Refused(csrfEdit) == RefusedText && await Sql($"""SELECT "Description" FROM "Photos" WHERE "Id"={cookieUpId}""") == "uploaded with the session cookie");
var otherEdit = await cookieHttp.SendAsync(WithSession(EditRequest("changed by someone else"), otherCookie));
Check("cookie: edit by another user -> 403, description unchanged", (int)otherEdit.StatusCode == 403
    && await Sql($"""SELECT "Description" FROM "Photos" WHERE "Id"={cookieUpId}""") == "uploaded with the session cookie", $"{(int)otherEdit.StatusCode}");
var ownerEdit = await cookieHttp.SendAsync(WithSession(EditRequest("edited with the session cookie"), userCookie));
Check("cookie: owner edit with Origin -> success; description changed; the objects are untouched",
    ownerEdit.IsSuccessStatusCode && await Sql($"""SELECT "Description" FROM "Photos" WHERE "Id"={cookieUpId}""") == "edited with the session cookie"
    && (await ObjectBytes(cookieKey))!.AsSpan().SequenceEqual(cookieImage!), $"{(int)ownerEdit.StatusCode}");

// Owner deletion.
var otherDelete = await cookieHttp.SendAsync(WithSession(new HttpRequestMessage(HttpMethod.Delete, $"/api/photos/{cookieUpId}"), otherCookie));
var csrfDelete = await cookieHttp.SendAsync(WithSession(new HttpRequestMessage(HttpMethod.Delete, $"/api/photos/{cookieUpId}"), userCookie, origin: false));
Check("cookie: delete by another user -> 403; delete without Origin -> 403; row and both objects are still there",
    (int)otherDelete.StatusCode == 403 && await Refused(csrfDelete) == RefusedText && await Sql($"""SELECT count(*) FROM "Photos" WHERE "Id"={cookieUpId}""") == "1"
    && await ObjectBytes(cookieKey) is not null && await ObjectBytes(PhotoFileNames.ThumbnailKey(cookieKey)) is not null);
var ownerDelete = await cookieHttp.SendAsync(WithSession(new HttpRequestMessage(HttpMethod.Delete, $"/api/photos/{cookieUpId}"), userCookie));
Check("cookie: owner delete with Origin -> 204; row gone; both objects deleted; upload history stays",
    (int)ownerDelete.StatusCode == 204 && await Sql($"""SELECT count(*) FROM "Photos" WHERE "Id"={cookieUpId}""") == "0"
    && await ObjectBytes(cookieKey) is null && await ObjectBytes(PhotoFileNames.ThumbnailKey(cookieKey)) is null
    && await Sql($"""SELECT count(*) FROM "UploadHistories" WHERE "PhotoId"={cookieUpId}""") == "1", $"{(int)ownerDelete.StatusCode}");

// Admin deletion and shared-file protection.
var adminTarget = await cookieHttp.SendAsync(CookieUpload(userCookie, description: "admin deletes this"));
var adminTargetId = (await adminTarget.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
var adminTargetKey = await Sql($"""SELECT "StoredFilePath" FROM "Photos" WHERE "Id"={adminTargetId}""");
var userAsAdmin = await cookieHttp.SendAsync(WithSession(new HttpRequestMessage(HttpMethod.Delete, $"/api/admin/photos/{adminTargetId}"), userCookie));
var csrfAdmin = await cookieHttp.SendAsync(WithSession(new HttpRequestMessage(HttpMethod.Delete, $"/api/admin/photos/{adminTargetId}"), adminCookie, origin: false));
Check("cookie: admin delete by a normal user -> 403; by the admin without Origin -> 403; both objects are still there",
    (int)userAsAdmin.StatusCode == 403 && await Refused(csrfAdmin) == RefusedText && await ObjectBytes(adminTargetKey) is not null && await ObjectBytes(PhotoFileNames.ThumbnailKey(adminTargetKey)) is not null);
var twinOfTarget = await Sql($"""
    INSERT INTO "Photos" ("Description","Author","OwnerId","UploadedAtUtc","OriginalFileName","OriginalFormat","OriginalFileSizeBytes","StoredFilePath","StoredFormat","StoredFileSizeBytes","Width","Height")
    SELECT 'cookie twin', "Author", "OwnerId", "UploadedAtUtc", "OriginalFileName", "OriginalFormat", "OriginalFileSizeBytes", "StoredFilePath", "StoredFormat", "StoredFileSizeBytes", "Width", "Height"
    FROM "Photos" WHERE "Id"={adminTargetId} RETURNING "Id"
    """);
var adminDelete = await cookieHttp.SendAsync(WithSession(new HttpRequestMessage(HttpMethod.Delete, $"/api/admin/photos/{adminTargetId}"), adminCookie));
Check("cookie: admin delete with Origin -> 204; the key is still used by another photo, so BOTH objects are kept",
    (int)adminDelete.StatusCode == 204 && await ObjectBytes(adminTargetKey) is not null && await ObjectBytes(PhotoFileNames.ThumbnailKey(adminTargetKey)) is not null, $"{(int)adminDelete.StatusCode}");
var adminDeleteTwin = await cookieHttp.SendAsync(WithSession(new HttpRequestMessage(HttpMethod.Delete, $"/api/admin/photos/{twinOfTarget}"), adminCookie));
Check("cookie: deleting the last photo with that key removes both objects; activity admin.photos.delete 204 by the admin",
    (int)adminDeleteTwin.StatusCode == 204 && await ObjectBytes(adminTargetKey) is null && await ObjectBytes(PhotoFileNames.ThumbnailKey(adminTargetKey)) is null
    && await SqlWhenEqual($"""SELECT "StatusCode" || '|' || "ActorRole" FROM "ActivityLogs" WHERE "Action"='{ActivityActions.AdminPhotoDelete}' AND "TargetId"='{twinOfTarget}' ORDER BY "Id" DESC LIMIT 1""", "204|Admin") == "204|Admin");

// Subscription: quota with the cookie; a refused upload does not use quota; a refused package change changes nothing.
var refusedFree = await cookieHttp.SendAsync(CookieUpload(freeCookie, origin: false));
var freeCookieResults = new List<int>();
for (var i = 0; i < 3; i++) freeCookieResults.Add((int)(await cookieHttp.SendAsync(CookieUpload(freeCookie, description: $"free cookie {i}"))).StatusCode);
var keysAtCookieLimit = await Keys();
var overCookieLimit = await cookieHttp.SendAsync(CookieUpload(freeCookie, description: "over the limit"));
Check("cookie: FREE quota: the refused (no Origin) upload used no quota; three uploads 201; the 4th 403; nothing stored for it",
    (int)refusedFree.StatusCode == 403 && freeCookieResults.All(s => s == 201) && (int)overCookieLimit.StatusCode == 403
    && (await Keys()).SequenceEqual(keysAtCookieLimit) && await Count("UploadHistories", "UserId", cookieFree.Id) == "3", string.Join(",", freeCookieResults));
var subscription = await (await cookieHttp.SendAsync(WithSession(new HttpRequestMessage(HttpMethod.Get, "/api/subscription"), freeCookie, origin: false))).Content.ReadFromJsonAsync<JsonElement>();
Check("cookie: GET /api/subscription shows FREE with 0 uploads left today", subscription.GetProperty("currentPackage").GetString() == "FREE" && subscription.GetProperty("remainingUploadsToday").GetInt32() == 0);
var csrfChange = await cookieHttp.SendAsync(WithSession(new HttpRequestMessage(HttpMethod.Post, "/api/subscription/change") { Content = JsonContent.Create(new { package = "GOLD" }) }, freeCookie, origin: false));
Check("cookie: package change without Origin -> 403, nothing pending",
    await Refused(csrfChange) == RefusedText && await Sql($"""SELECT coalesce("PendingPackage",'') FROM "AspNetUsers" WHERE "Id"='{cookieFree.Id}'""") == "");
var change = await cookieHttp.SendAsync(WithSession(new HttpRequestMessage(HttpMethod.Post, "/api/subscription/change") { Content = JsonContent.Create(new { package = "GOLD" }) }, freeCookie));
Check("cookie: package change with Origin -> success, GOLD pending", change.IsSuccessStatusCode
    && await Sql($"""SELECT coalesce("PendingPackage",'') FROM "AspNetUsers" WHERE "Id"='{cookieFree.Id}'""") == "GOLD", $"{(int)change.StatusCode}");

// Logout ends this cookie's use in the browser; the cookie values are never in the server log.
var logout = await cookieHttp.SendAsync(WithSession(new HttpRequestMessage(HttpMethod.Post, "/api/auth/logout"), userCookie));
Check("cookie: logout with Origin -> 204 and the cookie is deleted", (int)logout.StatusCode == 204 && SessionCookieOf(logout).StartsWith("PhotoApp.Session=;"));
Check("cookie: no session cookie value appears in the API log",
    new[] { userCookie, otherCookie, adminCookie, freeCookie }.All(c => !main.Output.Contains(c.Split('=', 2)[1])));

// --- an object that is missing in S3 (switching providers does not move files): 404, never 500
var lostUp = await http.SendAsync(UploadRequest(gold.Token, "object removed"));
var lostId = (await lostUp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
var lostKey = await Sql($"""SELECT "StoredFilePath" FROM "Photos" WHERE "Id"={lostId}""");
await raw.DeleteObjectAsync(target.Bucket, lostKey);
await raw.DeleteObjectAsync(target.Bucket, PhotoFileNames.ThumbnailKey(lostKey));
Check("objects missing in S3: image 404, thumbnail 404", (await Get(http, $"/api/photos/{lostId}/image")).Status == 404 && (await Get(http, $"/api/photos/{lostId}/thumbnail")).Status == 404);
var lostDl = await Get(http, $"/api/photos/{lostId}/download");
Check("objects missing in S3: download 404 'The photo file was not found.', processed download 404",
    lostDl.Status == 404 && System.Text.Encoding.UTF8.GetString(lostDl.Body) == "The photo file was not found." && (await Get(http, $"/api/photos/{lostId}/download/processed?width=10")).Status == 404);
Check("objects missing in S3: an admin can still delete the photo (deleting missing objects is no error)",
    (int)(await http.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/admin/photos/{lostId}") { Headers = { Authorization = new("Bearer", admin.Token) } })).StatusCode == 204);

// --- failure handling: S3 down, and a bucket that does not exist. Never 404, never a fallback, no detail to clients.
const string Generic = "An unexpected error occurred. Please try again.";
var closedPort = FreeLoopbackPort();
foreach (var (name, bucket, endpoint) in new[] { ("s3-down", target.Bucket, $"http://127.0.0.1:{closedPort}"), ("bucket-missing", "photoapp-regression-missing", target.Endpoint) })
{
    var broken = await StartApi(name, bucket, endpoint);
    Check($"{name}: the API still starts (startup does not contact S3) and logs the S3 provider", broken.BaseAddress is not null && broken.Output.Contains("Photo storage provider: S3"));
    if (broken.BaseAddress is null) continue;
    using var brokenHttp = new HttpClient { BaseAddress = broken.BaseAddress, Timeout = TimeSpan.FromSeconds(240) };
    foreach (var url in new[] { "/api/photos/2/image", "/api/photos/3/thumbnail", "/api/photos/5/thumbnail", "/api/photos/2/download", "/api/photos/2/download/processed?width=10" })
    {
        var r = await Get(brokenHttp, url);
        var text = System.Text.Encoding.UTF8.GetString(r.Body);
        Check($"{name}: {url} -> 500 with only the general message (not 404, no fallback)", r.Status == 500 && text == Generic, $"{r.Status} {text}");
    }
    // The uploader signs in through THIS API process, so the upload is authenticated and reaches the storage.
    var uploader = await NewUser($"s3-{name}", "GOLD", client: brokenHttp);
    var probeAuth = await brokenHttp.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/api/auth/me") { Headers = { Authorization = new("Bearer", uploader.Token) } });
    Check($"{name}: the uploader's token, issued by this API process, is accepted by it (/api/auth/me -> 200)", (int)probeAuth.StatusCode == 200, $"{(int)probeAuth.StatusCode}");
    var photosBefore = await Count("Photos", "OwnerId", uploader.Id);
    var historyBefore = await Count("UploadHistories", "UserId", uploader.Id);
    var keysBeforeFailure = await Keys();
    var failedUpload = await brokenHttp.SendAsync(UploadRequest(uploader.Token, "while S3 is unavailable"));
    var failedText = await failedUpload.Content.ReadAsStringAsync();
    Check($"{name}: authenticated upload -> 500 'The photo could not be saved. Please try again.'", (int)failedUpload.StatusCode == 500 && failedText.Contains("The photo could not be saved"), $"{(int)failedUpload.StatusCode} {failedText}");
    Check($"{name}: the upload reached the S3 storage failure path (server log: 'S3 storage could not save a photo file')", broken.Output.Contains("S3 storage could not save a photo file"));
    Check($"{name}: no photo row, no upload history (no quota used), no object, no temporary file",
        await Count("Photos", "OwnerId", uploader.Id) == photosBefore && await Count("UploadHistories", "UserId", uploader.Id) == historyBefore
        && (await Keys()).SequenceEqual(keysBeforeFailure) && !Directory.EnumerateFileSystemEntries(Path.Combine(work, "api-" + name, "upload-temp")).Any());
    var uploaderActivity = "";
    for (var i = 0; i < 50 && uploaderActivity == ""; i++)   // activity rows are written asynchronously
    {
        uploaderActivity = await Sql($"""SELECT string_agg("StatusCode" || '|' || "IsSuccessful", ',') FROM "ActivityLogs" WHERE "Action"='{ActivityActions.PhotoUpload}' AND "UserId"='{uploader.Id}'""");
        if (uploaderActivity == "") await Task.Delay(100);
    }
    Check($"{name}: the uploader's only upload activity is the failed one (500, not successful); no successful upload was logged",
        uploaderActivity == "500|false", uploaderActivity);
    Check($"{name}: activity logged as 500 for the image of photo 2", (await LastActivity(ActivityActions.PhotoImage, "2")).StartsWith("500|false"));
    // The same failure with the browser session cookie: signed in through THIS API process, upload with Origin.
    using var brokenCookieHttp = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = broken.BaseAddress, Timeout = TimeSpan.FromSeconds(240) };
    var brokenCookie = await CookieLogin($"s3-{name}@s3-test.local", brokenCookieHttp);
    var keysBeforeCookieFailure = await Keys();
    var cookieFailedUpload = await brokenCookieHttp.SendAsync(CookieUpload(brokenCookie, description: "cookie upload while S3 is unavailable"));
    Check($"{name}: cookie upload -> 500 'could not be saved'; no row, no upload history, no object",
        brokenCookie != "" && (int)cookieFailedUpload.StatusCode == 500 && (await cookieFailedUpload.Content.ReadAsStringAsync()).Contains("The photo could not be saved")
        && await Count("Photos", "OwnerId", uploader.Id) == photosBefore && await Count("UploadHistories", "UserId", uploader.Id) == historyBefore
        && (await Keys()).SequenceEqual(keysBeforeCookieFailure), $"{(int)cookieFailedUpload.StatusCode}");
    broken.Dispose();
    Check($"{name}: the server log names the S3 problem but contains no key id, secret or test endpoint address",
        broken.Output.Contains("S3 storage could not") && !broken.Output.Contains(target.AccessKey) && !broken.Output.Contains(target.SecretKey)
        && !broken.Output.Contains("127.0.0.1:5436") && !broken.Output.Contains($"127.0.0.1:{closedPort}"));
    Check($"{name}: Local storage was never used (no local uploads folder)", !Directory.Exists(Path.Combine(work, "api-" + name, "local-uploads-must-not-exist")));
}

// --- final state
main.Dispose();
Check("main API log: no key id, no secret", !main.Output.Contains(target.AccessKey) && !main.Output.Contains(target.SecretKey));
Check("every API process started by this harness has stopped", processes.All(p => p.HasExited));
Check("no temporary upload file is left in any API folder", processes.All(p => !Directory.EnumerateFileSystemEntries(Path.Combine(p.Folder, "upload-temp")).Any()));
// Clean-up of this suite's objects: the bucket was created for this run, and every object except the marker was
// written by this suite (checked fresh at the start).
foreach (var key in await Keys()) await raw.DeleteObjectAsync(target.Bucket, key);
Check("clean-up: only the run's marker is left in the test bucket", (await Keys()).Count == 0);

Console.WriteLine($"\n{pass} passed, {fail} failed");
return fail == 0 ? 0 : 1;

static int FreeLoopbackPort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

// ---------------------------------------------------------------------------------------------------------------------

// One API process started by this harness: tests/output/api-build on 127.0.0.1 with a free port.
sealed class ApiProcess : IDisposable
{
    private readonly Process _process;
    private readonly System.Text.StringBuilder _output = new();
    public string Folder { get; }
    public Uri? BaseAddress { get; private set; }
    public string Output { get { lock (_output) return _output.ToString(); } }
    public bool HasExited => _process.HasExited;

    private ApiProcess(Process process, string folder) { _process = process; Folder = folder; }

    public static async Task<ApiProcess> StartAsync(string apiDll, string folder, Dictionary<string, string> env)
    {
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(apiDll);
        start.ArgumentList.Add("--urls");
        start.ArgumentList.Add("http://127.0.0.1:0");
        foreach (var key in start.Environment.Keys.ToList())
        {
            if (new[] { "Storage__", "PhotoStorage__", "PhotoUpload__", "AWS_", "ASPNETCORE_", "DOTNET_ENVIRONMENT", "ConnectionStrings__", "ExternalAuth__" }
                .Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                start.Environment.Remove(key);
            }
        }
        foreach (var (key, value) in env) start.Environment[key] = value;

        var api = new ApiProcess(Process.Start(start)!, folder);
        var listening = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLine(string? line)
        {
            if (line is null) return;
            lock (api._output) api._output.AppendLine(line);
            var match = Regex.Match(line, @"Now listening on: (http://127\.0\.0\.1:\d+)");
            if (match.Success) listening.TrySetResult(new Uri(match.Groups[1].Value));
        }
        api._process.OutputDataReceived += (_, e) => OnLine(e.Data);
        api._process.ErrorDataReceived += (_, e) => OnLine(e.Data);
        api._process.BeginOutputReadLine();
        api._process.BeginErrorReadLine();
        var exited = api._process.WaitForExitAsync();
        var first = await Task.WhenAny(listening.Task, exited, Task.Delay(TimeSpan.FromSeconds(90)));
        api.BaseAddress = first == listening.Task ? listening.Task.Result : null;
        return api;
    }

    public void Dispose()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);   // only the process this harness started
            _process.WaitForExit();
        }
        _process.WaitForExit();
    }
}

class HarnessGuardException(string message) : Exception(message);

record S3Target(string Endpoint, string Bucket, string AccessKey, string SecretKey, string RunId)
{
    public const string MarkerKey = "photoapp-regression-marker.txt";
}

static class AwsIsolation
{
    public static void Apply(string work)
    {
        foreach (var key in Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(k => k.StartsWith("AWS_", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            Environment.SetEnvironmentVariable(key, null);
        }
        Environment.SetEnvironmentVariable("AWS_CONFIG_FILE", Path.Combine(work, "no-aws-config"));
        Environment.SetEnvironmentVariable("AWS_SHARED_CREDENTIALS_FILE", Path.Combine(work, "no-aws-credentials"));
        Environment.SetEnvironmentVariable("AWS_EC2_METADATA_DISABLED", "true");
        Amazon.AWSConfigs.AWSProfilesLocation = Path.Combine(work, "no-aws-credentials");
    }
}

// The database guard of storage-tests.cs plus the S3 guard of s3-storage-tests.cs. Anything unexpected -> exit 2.
static class Guard
{
    static string Need(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : throw new HarnessGuardException($"{name} is missing");

    static void Require(bool ok, string reason) { if (!ok) throw new HarnessGuardException(reason); }

    public static async Task<(string Cs, string Work, string ApiDll, string Images, S3Target Target)> VerifyAsync()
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

        var work = Path.GetFullPath(Need("HARNESS_WORK")).TrimEnd(Path.DirectorySeparatorChar);
        var rel = Path.GetRelativePath(outputDir, work);
        Require(rel != "." && !rel.StartsWith("..") && !Path.IsPathRooted(rel), $"path is outside {outputDir}: {work}");
        var current = outputDir;
        foreach (var part in rel.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, part);
            Require(Path.Exists(current), $"HARNESS_WORK does not exist: {work}");
            Require(!File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint), $"path contains a symbolic link or junction: {current}");
        }
        Require(!Directory.EnumerateFileSystemEntries(work).Any(), "HARNESS_WORK must be empty");
        var apiDll = Path.Combine(outputDir, "api-build", "PhotoApp.Api.dll");
        Require(File.Exists(apiDll) && File.Exists(Path.Combine(outputDir, "api-build", "AWSSDK.S3.dll")), "tests/output/api-build with AWSSDK.S3 does not exist (run test-env.sh setup first)");
        var images = Path.GetFullPath(Need("HARNESS_IMAGES"));
        Require(new[] { "patches.png", "patches.jpg", "patches.bmp" }.All(f => File.Exists(Path.Combine(images, f))), "HARNESS_IMAGES must contain patches.png, .jpg and .bmp");

        var endpoint = Need("S3_TEST_ENDPOINT");
        var bucket = Need("S3_TEST_BUCKET");
        var accessKey = Need("S3_TEST_ACCESS_KEY");
        var secretKey = Need("S3_TEST_SECRET_KEY");
        var runId = Need("S3_TEST_RUN_ID");
        Require(endpoint == "http://127.0.0.1:5436", "S3_TEST_ENDPOINT must be exactly http://127.0.0.1:5436");
        Require(bucket == "photoapp-regression-test", "S3_TEST_BUCKET must be exactly photoapp-regression-test");
        Require(Regex.IsMatch(accessKey, "^photoapp-test-[0-9a-f]{16}$"), "S3_TEST_ACCESS_KEY is not a synthetic test key of this run");
        Require(Regex.IsMatch(secretKey, "^[0-9a-f]{40}$"), "S3_TEST_SECRET_KEY is not a synthetic test secret");
        Require(Regex.IsMatch(runId, @"^run-\d{8}T\d{6}Z$"), "S3_TEST_RUN_ID is not a test run id");

        // Live identity of the database (read-only), as in every database harness.
        await using var connection = new NpgsqlConnection(cs);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT current_database() || '|' || (SELECT system_identifier FROM pg_control_system())", connection);
        var identity = Convert.ToString(await command.ExecuteScalarAsync());
        Require(identity == $"photoapp_regression_test|{expectedSysid}", $"database identity mismatch: {identity}");
        return (cs, work, apiDll, images, new S3Target(endpoint, bucket, accessKey, secretKey, runId));
    }
}

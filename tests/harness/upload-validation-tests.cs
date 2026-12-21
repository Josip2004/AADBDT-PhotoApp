#:sdk Microsoft.NET.Sdk.Web
#:project ../../backend/PhotoApp.Api/PhotoApp.Api.csproj
#:property NoWarn=NU1903
#:property PublishAot=false

// Step 9C.3: Chain of Responsibility for the upload request checks (Photos/Upload/UploadValidationHandler*.cs).
// Offline only: no database (any attempt to open a connection throws), no Docker, no network, no files written,
// no storage (the writer and deleter are fakes that only count calls), and no configuration files are read.
// Run:  dotnet run --file upload-validation-tests.cs

using System.Data.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using PhotoApp.Api.Activity;
using PhotoApp.Api.Data;
using PhotoApp.Api.DTOs;
using PhotoApp.Api.Photos;
using PhotoApp.Api.Subscription;

int pass = 0, fail = 0;
void Check(string name, bool ok, string detail = "") { if (ok) pass++; else fail++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(!ok && detail != "" ? "  -> " + detail : "")}"); }
void Section(string name) => Console.WriteLine($"\n== {name}");

const string NoFile = "Please choose an image file.";
const string ResizeError = "Resize width and height must be between 1 and 10000.";
const string FormatError = "Output format must be JPG, PNG or BMP.";

IFormFile MakeFile(int length) => new FormFile(new MemoryStream(new byte[length]), 0, length, "File", "photo.png");

PhotoUploadRequest Valid() => new()
{
    File = MakeFile(10),
    Description = "A valid description",
    Hashtags = ["sea", "summer_2026"],
    Width = 800,
    Height = 600,
    Format = "png"
};

var chain = UploadValidationChain.Create();

// ---------------------------------------------------------------------------------------------------------
Section("1. A valid request passes the whole chain");
Check("valid request: no error", chain.Handle(Valid()) is null);
Check("valid request without optional values: no error",
    chain.Handle(new PhotoUploadRequest { File = MakeFile(1), Description = "x" }) is null);

var calls = new List<string>();
var a = new RecordingHandler("A", null, calls);
a.SetNext(new RecordingHandler("B", null, calls)).SetNext(new RecordingHandler("C", null, calls));
Check("every handler accepts: all handlers run, in order, result null", a.Handle(Valid()) is null && string.Join(",", calls) == "A,B,C", string.Join(",", calls));

// ---------------------------------------------------------------------------------------------------------
Section("2. A failing handler stops the chain (short-circuit)");
calls.Clear();
var first = new RecordingHandler("A", null, calls);
first.SetNext(new RecordingHandler("B", "error B", calls)).SetNext(new RecordingHandler("C", "error C", calls));
var stopped = first.Handle(Valid());
Check("B fails: result is B's error", stopped == "error B", stopped ?? "null");
Check("B fails: C never runs", string.Join(",", calls) == "A,B", string.Join(",", calls));
calls.Clear();
var failsFirst = new RecordingHandler("A", "error A", calls);
failsFirst.SetNext(new RecordingHandler("B", null, calls));
Check("first fails: nothing after it runs", failsFirst.Handle(Valid()) == "error A" && string.Join(",", calls) == "A");
Check("SetNext returns the handler it connected", ReferenceEquals(a.SetNext(first), first));

// ---------------------------------------------------------------------------------------------------------
Section("3. Each real handler rejects its own invalid input (status 400 messages unchanged)");
var empty = Valid(); empty.File = MakeFile(0);
var missing = Valid(); missing.File = null;
Check("FileRequiredHandler: no file", new FileRequiredHandler().Handle(missing) == NoFile);
Check("FileRequiredHandler: empty file", new FileRequiredHandler().Handle(empty) == NoFile);
Check("FileRequiredHandler: file present", new FileRequiredHandler().Handle(Valid()) is null);

var meta = new DescriptionAndHashtagsHandler();
Check("DescriptionAndHashtagsHandler: missing description", meta.Handle(With(r => r.Description = "   ")) == "Description is required.");
Check("DescriptionAndHashtagsHandler: too long description", meta.Handle(With(r => r.Description = new string('d', 1001))) == "Description can have at most 1000 characters.");
Check("DescriptionAndHashtagsHandler: control character", meta.Handle(With(r => r.Description = "bad\u0001text")) == "Description contains invalid characters.");
Check("DescriptionAndHashtagsHandler: too many hashtags", meta.Handle(With(r => r.Hashtags = Enumerable.Range(0, 21).Select(i => $"t{i}").ToList())) == "A photo can have at most 20 hashtags.");
Check("DescriptionAndHashtagsHandler: invalid hashtag", meta.Handle(With(r => r.Hashtags = ["bad tag!"])) == "Hashtags can contain only letters, digits and underscores, up to 50 characters each.");
Check("DescriptionAndHashtagsHandler: valid", meta.Handle(Valid()) is null);

var resize = new ResizeValuesHandler();
foreach (var (w, h) in new (int?, int?)[] { (0, null), (null, 0), (-1, 10), (10_001, 10), (10, 10_001) })
    Check($"ResizeValuesHandler: width {w?.ToString() ?? "none"}, height {h?.ToString() ?? "none"} rejected", resize.Handle(With(r => { r.Width = w; r.Height = h; })) == ResizeError);
foreach (var (w, h) in new (int?, int?)[] { (null, null), (1, 1), (10_000, 10_000), (500, null) })
    Check($"ResizeValuesHandler: width {w?.ToString() ?? "none"}, height {h?.ToString() ?? "none"} accepted", resize.Handle(With(r => { r.Width = w; r.Height = h; })) is null);

var format = new OutputFormatHandler();
foreach (var f in new[] { "gif", "webp", "", " " })
    Check($"OutputFormatHandler: '{f}' rejected", format.Handle(With(r => r.Format = f)) == FormatError);
foreach (var f in new[] { null, "jpg", " png ", "BMP" })
    Check($"OutputFormatHandler: '{f ?? "none"}' accepted", format.Handle(With(r => r.Format = f)) is null);

// ---------------------------------------------------------------------------------------------------------
Section("4. Same result as the original Validate() for every combination (order and error precedence)");
IFormFile?[] files = [null, MakeFile(0), MakeFile(5)];
string?[] descriptions = [null, "", "  ok  ", new string('d', 1001), "bad\u0001", "fine"];
List<string>?[] tagLists = [null, ["ok"], ["#Sea", "sea"], ["bad tag"], Enumerable.Range(0, 21).Select(i => $"t{i}").ToList()];
int?[] sizes = [null, 1, 0, 10_001];
string?[] formats = [null, "", " jpg ", "gif"];
int combinations = 0, mismatches = 0;
string firstMismatch = "";
foreach (var file in files)
foreach (var description in descriptions)
foreach (var tags in tagLists)
foreach (var width in sizes)
foreach (var height in sizes)
foreach (var fmt in formats)
{
    var request = new PhotoUploadRequest { File = file, Description = description, Hashtags = tags, Width = width, Height = height, Format = fmt };
    var expected = OriginalValidate(request);
    var actual = chain.Handle(request);
    combinations++;
    if (expected != actual && mismatches++ == 0) firstMismatch = $"desc={description} w={width} fmt={fmt}: expected '{expected}', got '{actual}'";
}
Check($"{combinations} combinations: chain result equals the original", mismatches == 0, $"{mismatches} mismatches; {firstMismatch}");

var allWrong = new PhotoUploadRequest { File = null, Description = "", Hashtags = ["bad tag"], Width = 0, Format = "gif" };
Check("everything wrong: the file message wins (file checked first)", chain.Handle(allWrong) == NoFile);
allWrong.File = MakeFile(3);
Check("then the description message", chain.Handle(allWrong) == "Description is required.");
allWrong.Description = "ok";
Check("then the hashtag message", chain.Handle(allWrong)!.StartsWith("Hashtags can contain"));
allWrong.Hashtags = null;
Check("then the resize message", chain.Handle(allWrong) == ResizeError);
allWrong.Width = null;
Check("then the format message", chain.Handle(allWrong) == FormatError);
allWrong.Format = "jpg";
Check("and finally no error", chain.Handle(allWrong) is null);

// ---------------------------------------------------------------------------------------------------------
Section("5. PhotoUploadService: an invalid request returns 400 before any database or storage work");
var harnessRoot = Path.Combine(Path.GetTempPath(), "photoapp-upload-validation-harness-not-created");
var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
{
    ["PhotoStorage:RootPath"] = "store",
    ["PhotoUpload:TempPath"] = "temp"
}).Build();
var writer = new CountingWriter();
var deleter = new CountingDeleter();
var options = new DbContextOptionsBuilder<AppDbContext>()
    .UseNpgsql("Host=guard.invalid;Port=1;Database=guard_not_real;Username=guard_not_real;Password=guard_not_real")
    .AddInterceptors(new NoDatabaseInterceptor())
    .Options;
using var context = new AppDbContext(options);
var service = new PhotoUploadService(
    context,
    new SubscriptionService(context, [], new ActivityPublisher([], NullLogger<ActivityPublisher>.Instance)),
    new ImageProcessor(),
    writer,
    deleter,
    new UploadTempFolder(configuration, new FakeEnvironment(harnessRoot)),
    new HashtagService(context),
    NullLogger<PhotoUploadService>.Instance);

var invalidCases = new (string Name, PhotoUploadRequest Request, string Message)[]
{
    ("no file", With(r => r.File = null), NoFile),
    ("missing description", With(r => r.Description = null), "Description is required."),
    ("invalid hashtag", With(r => r.Hashtags = ["a-b"]), "Hashtags can contain only letters, digits and underscores, up to 50 characters each."),
    ("resize out of range", With(r => r.Height = 20_000), ResizeError),
    ("unsupported format", With(r => r.Format = "tiff"), FormatError),
};
foreach (var (name, request, message) in invalidCases)
{
    PhotoUploadResult? result = null;
    Exception? error = null;
    try { result = await service.UploadAsync("user-1", "author", request); } catch (Exception e) { error = e; }
    Check($"service, {name}: 400 with the original message, no exception", error is null && result?.StatusCode == 400 && result.Error == message,
        error?.Message ?? $"{result?.StatusCode} {result?.Error}");
}

using var cancelled = new CancellationTokenSource();
cancelled.Cancel();
var cancelledResult = await service.UploadAsync("user-1", "author", With(r => r.File = null), cancelled.Token);
Check("service, invalid request with a cancelled token: still 400 (validation runs before the cancellation points, as before)",
    cancelledResult.StatusCode == 400 && cancelledResult.Error == NoFile);
Check("no storage writes or deletes happened during validation", writer.Calls == 0 && deleter.Calls == 0, $"writes {writer.Calls}, deletes {deleter.Calls}");
Check("no database connection was attempted", NoDatabaseInterceptor.Attempts == 0, $"{NoDatabaseInterceptor.Attempts} attempts");
Check("nothing was written to the disk", !Directory.Exists(harnessRoot));

// A valid request gets past the chain and reaches the quick package-limit check, which needs the database:
// the guard stops it there. This proves the chain does not end the upload for a valid request.
Exception? limitError = null;
try { await service.UploadAsync("user-1", "author", Valid()); } catch (Exception e) { limitError = e; }
Check("service, valid request: passes the chain and reaches the database limit check (stopped by the guard)",
    limitError is not null && NoDatabaseInterceptor.Attempts > 0 && writer.Calls == 0, limitError?.GetType().Name ?? "no exception");

// ---------------------------------------------------------------------------------------------------------
Section("6. The quota checks in PhotoUploadService are unchanged (source order)");
var source = File.ReadAllText(Path.Combine("..", "..", "backend", "PhotoApp.Api", "Photos", "Upload", "PhotoUploadService.cs"));
int At(string text) => source.IndexOf(text, StringComparison.Ordinal);
int Count(string text) => source.Split(text).Length - 1;
Check("the service calls only the first handler of the chain", Count("RequestChecks.Handle(request)") == 1 && Count("Validate(") == 0);
Check("the chain runs before the quick package-limit check", At("RequestChecks.Handle(request)") < At("// Quick check"));
Check("two package-limit checks remain: the quick one and the one inside the transaction", Count("_subscriptionService.CheckUploadLimitsAsync(userId, file.Length)") == 2);
var begin = At("BeginTransactionAsync()");
var lockUser = At("LockUserAsync(userId)");
var recheck = source.IndexOf("CheckUploadLimitsAsync(userId, file.Length)", lockUser, StringComparison.Ordinal);
var addPhoto = At("_context.Photos.Add(photo)");
var commit = At("transaction.CommitAsync()");
Check("inside the transaction: lock the user, then check the limit again, then save, then commit",
    begin > 0 && begin < lockUser && lockUser < recheck && recheck < addPhoto && addPhoto < commit);
Check("the handlers have no database, storage or subscription dependency",
    !Regex(File.ReadAllText(Path.Combine("..", "..", "backend", "PhotoApp.Api", "Photos", "Upload", "UploadValidationHandlers.cs"))));

Console.WriteLine($"\nRESULT upload-validation-harness: {pass} passed, {fail} failed");
return fail == 0 ? 0 : 1;

static bool Regex(string text) =>
    System.Text.RegularExpressions.Regex.IsMatch(text, "AppDbContext|SubscriptionService|IPhotoFile|IPhotoStorage|_context");

static PhotoUploadRequest With(Action<PhotoUploadRequest> change)
{
    var request = new PhotoUploadRequest
    {
        File = new FormFile(new MemoryStream(new byte[10]), 0, 10, "File", "photo.png"),
        Description = "A valid description",
        Hashtags = ["sea"],
        Width = 800,
        Height = 600,
        Format = "png"
    };
    change(request);
    return request;
}

// PhotoUploadService.Validate as it was before Step 9C.3, kept as the reference.
static string? OriginalValidate(PhotoUploadRequest request)
{
    var description = request.Description?.Trim() ?? "";
    var hashtags = PhotoMetadataRules.NormalizeHashtags(request.Hashtags);
    var outputFormat = request.Format?.Trim().ToUpperInvariant();

    if (request.File is null || request.File.Length == 0)
    {
        return "Please choose an image file.";
    }

    var metadataError = PhotoMetadataRules.ValidateDescription(description) ?? PhotoMetadataRules.ValidateHashtags(hashtags);

    if (metadataError is not null)
    {
        return metadataError;
    }

    if (!IsValidResizeValue(request.Width) || !IsValidResizeValue(request.Height))
    {
        return $"Resize width and height must be between 1 and {ImageProcessor.MaxSideLength}.";
    }

    if (outputFormat is not null && !ImageProcessor.IsSupportedFormat(outputFormat))
    {
        return "Output format must be JPG, PNG or BMP.";
    }

    return null;

    static bool IsValidResizeValue(int? value) => value is null || (value >= 1 && value <= ImageProcessor.MaxSideLength);
}

// A test handler that records that it ran and either accepts or fails with a fixed message.
class RecordingHandler(string name, string? error, List<string> calls) : UploadValidationHandler
{
    protected override string? Check(PhotoUploadRequest request)
    {
        calls.Add(name);
        return error;
    }
}

class CountingWriter : IPhotoFileWriter
{
    public int Calls;
    public Task SaveAsync(string key, Stream content, string contentType, CancellationToken cancellationToken = default) { Calls++; return Task.CompletedTask; }
}

class CountingDeleter : IPhotoFileDeleter
{
    public int Calls;
    public Task DeleteAsync(string key, CancellationToken cancellationToken = default) { Calls++; return Task.CompletedTask; }
}

// Refuses every attempt to open a database connection, so the harness can never reach a database.
class NoDatabaseInterceptor : DbConnectionInterceptor
{
    public static int Attempts;

    public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        Attempts++;
        throw new InvalidOperationException("The upload validation harness must not open a database connection.");
    }

    public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        Attempts++;
        throw new InvalidOperationException("The upload validation harness must not open a database connection.");
    }
}

class FakeEnvironment(string contentRoot) : IWebHostEnvironment
{
    public string WebRootPath { get; set; } = contentRoot;
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    public string ApplicationName { get; set; } = "PhotoApp.Api";
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    public string ContentRootPath { get; set; } = contentRoot;
    public string EnvironmentName { get; set; } = "Production";
}

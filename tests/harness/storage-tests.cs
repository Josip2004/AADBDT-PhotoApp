#:sdk Microsoft.NET.Sdk.Web
#:project ../../backend/PhotoApp.Api/PhotoApp.Api.csproj
#:property NoWarn=NU1903
#:property PublishAot=false

// Step 9B.2: the local photo storage behind the storage interfaces, and the upload's cleanup after failures.
//   Part 1  PhotoFileNames: which storage keys are allowed (no database, no files).
//   Part 2  LocalPhotoStorage: the contract of IPhotoFileReader / IPhotoFileWriter / IPhotoFileDeleter, in a new
//           folder inside this suite's uploads folder (inside tests/output). Also links/junctions and the temp folder.
//   Part 3  The real PhotoUploadService against the DISPOSABLE database, with a test storage wrapper that fails,
//           collides or cancels on purpose: only files created by the upload are deleted, nothing is left half-done.
// Started by tests/scripts/run-tests.sh (suite "storage-harness") after a fresh database for this suite.
// Same guard as activation-tests.cs: anything missing or unexpected stops with exit code 2 before any write.
using System.Data.Common;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using PhotoApp.Api.Activity;
using PhotoApp.Api.Auth;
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

// The suite's temp folder (created by prepare in lib.sh) is the sibling "<uploads>-temp" inside the same run folder.
var tempDir = uploadsDir + "-temp";
if (!Directory.Exists(tempDir) || File.GetAttributes(tempDir).HasFlag(FileAttributes.ReparsePoint))
{
    Console.WriteLine("REFUSED: the upload temp folder does not exist or is a link");
    return 2;
}

int pass = 0, fail = 0, skip = 0;
void Check(string name, bool ok, string detail = "") { if (ok) pass++; else fail++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(!ok && detail != "" ? "  -> " + detail : "")}"); }
void Skip(string name, string reason) { skip++; Console.WriteLine($"SKIP  {name}  -> {reason}"); }

async Task<Exception?> Catch(Func<Task> action)
{
    try { await action(); return null; } catch (Exception exception) { return exception; }
}
bool Entries(string folder, out string[] names) { names = Directory.Exists(folder) ? Directory.GetFileSystemEntries(folder).Select(p => Path.GetFileName(p)).ToArray() : []; return true; }

var logs = new CapturedLogs();

// =====================================================================================
Console.WriteLine("== Part 1: storage keys (PhotoFileNames)");
var guid = Guid.NewGuid().ToString("N");
string[] validKeys = [$"{guid}.jpg", $"{guid}.png", $"{guid}.bmp", $"{guid}_thumb.jpg", "seed-2.png", "seed-4_thumb.jpg", "sentinel-a1b2c3.png", "x", "photo.v2.png", new string('a', 196) + ".png"];
foreach (var key in validKeys)
{
    Check($"valid key accepted: {(key.Length > 40 ? key[..20] + "...(" + key.Length + " chars)" : key)}", PhotoFileNames.IsValidKey(key));
}
(string Label, string? Key)[] invalidKeys =
[
    ("null", null), ("empty", ""), ("parent folder ../x.png", "../x.png"), ("parent folder ..\\x.png", "..\\x.png"), ("just ..", ".."),
    ("dot-dot inside a..b.png", "a..b.png"), ("folder a/b.png", "a/b.png"), ("folder a\\b.png", "a\\b.png"),
    ("absolute /etc/passwd", "/etc/passwd"), ("absolute C:\\x.png", "C:\\x.png"), ("drive-relative C:x.png", "C:x.png"),
    ("UNC \\\\server\\share\\x.png", "\\\\server\\share\\x.png"), ("alternate data stream x.png:hidden", "x.png:hidden"),
    ("reserved CON", "CON"), ("reserved con.png", "con.png"), ("reserved NUL.jpg", "NUL.jpg"), ("reserved LPT1.bmp", "LPT1.bmp"), ("reserved COM9", "COM9"),
    ("trailing dot x.png.", "x.png."), ("trailing space 'x.png '", "x.png "), ("leading space ' x.png'", " x.png"), ("leading dot .hidden", ".hidden"),
    ("leading dash -x.png", "-x.png"), ("wildcard x*.png", "x*.png"), ("question mark x?.png", "x?.png"), ("NUL character", "x\0.png"),
    ("non-ASCII ä.png", "ä.png"), ("201 characters", new string('a', 197) + ".png"), ("tab character", "x\t.png"),
];
foreach (var (label, key) in invalidKeys)
{
    Check($"invalid key rejected: {label}", !PhotoFileNames.IsValidKey(key));
}
Check("EnsureValid throws InvalidPhotoKeyException (an ArgumentException, not a storage failure)",
    await Catch(() => { PhotoFileNames.EnsureValid("../x.png"); return Task.CompletedTask; }) is InvalidPhotoKeyException { } e1 && e1 is ArgumentException);  // (it can never be a PhotoStorageException: the compiler rejects that check)
Check("thumbnail key unchanged: abc.png -> abc_thumb.jpg", PhotoFileNames.ThumbnailKey("abc.png") == "abc_thumb.jpg");
Check("thumbnail key unchanged for a GUID key", PhotoFileNames.ThumbnailKey($"{guid}.bmp") == $"{guid}_thumb.jpg");
Check("thumbnail key of seed-2.png is seed-2_thumb.jpg (the fixture names)", PhotoFileNames.ThumbnailKey("seed-2.png") == "seed-2_thumb.jpg");
Check("thumbnail key of an invalid key is refused", await Catch(() => { PhotoFileNames.ThumbnailKey("../evil.png"); return Task.CompletedTask; }) is InvalidPhotoKeyException);
var newKeys = Enumerable.Range(0, 50).Select(_ => PhotoFileNames.NewKey("PNG")).ToList();
Check("new keys are 32 hex characters + lower-case extension, valid and unique",
    newKeys.All(k => Regex.IsMatch(k, "^[0-9a-f]{32}\\.png$") && PhotoFileNames.IsValidKey(k)) && newKeys.Distinct().Count() == 50);

// =====================================================================================
Console.WriteLine("\n== Part 2: LocalPhotoStorage contract");

// A storage built exactly like the application builds it (AddPhotoStorage with Local selected), for the given root folder.
(WebApplication App, IPhotoStorage Storage) NewStorage(string rootPath, string? tempPath = null)
{
    var b = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = uploadsDir, EnvironmentName = "Production" });
    b.Configuration.Sources.Clear();
    b.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["PhotoStorage:RootPath"] = rootPath,
        ["PhotoUpload:TempPath"] = tempPath,   // null = not set (the default temp folder)
        ["Storage:Provider"] = "Local",         // Step 9B.3: Local selected explicitly
    });
    b.Logging.ClearProviders();
    b.Logging.AddProvider(logs);
    b.Services.AddPhotoStorage(b.Configuration);
    b.Services.AddSingleton<UploadTempFolder>();
    var a = b.Build();
    return (a, a.Services.GetRequiredService<IPhotoStorage>());
}

var root = Path.Combine(uploadsDir, "contract-store");
Check("the contract folder is new and inside this suite's uploads folder", !Path.Exists(root) && root.StartsWith(uploadsDir + Path.DirectorySeparatorChar));
var (contractApp, storage) = NewStorage(root);

Check("all storage interfaces are the same LocalPhotoStorage object",
    storage is LocalPhotoStorage
    // Step 9B.3: the concrete class is no longer registered itself (only the creator makes it), so no class can
    // depend on LocalPhotoStorage directly. Same-instance is still checked for all four interfaces below.
    && contractApp.Services.GetService<LocalPhotoStorage>() is null
    && ReferenceEquals(storage, contractApp.Services.GetRequiredService<IPhotoFileReader>())
    && ReferenceEquals(storage, contractApp.Services.GetRequiredService<IPhotoFileWriter>())
    && ReferenceEquals(storage, contractApp.Services.GetRequiredService<IPhotoFileDeleter>()));

// --- save and read back
var bytes = RandomNumberGenerator.GetBytes(300_000);
await storage.SaveAsync("contract-a.bin", new MemoryStream(bytes), "application/octet-stream");
Check("save creates the root folder and the file directly inside it", File.Exists(Path.Combine(root, "contract-a.bin")));
await using (var read = await storage.OpenReadAsync("contract-a.bin"))
{
    var copy = new MemoryStream();
    Check("the read stream starts at the beginning", read is not null && read.Position == 0);
    await read!.CopyToAsync(copy);
    Check("read returns exactly the saved bytes (300 000 bytes)", copy.ToArray().AsSpan().SequenceEqual(bytes));
}

// --- stream ownership
var source = new MemoryStream(bytes) { Position = 1000 };
await storage.SaveAsync("contract-pos.bin", source, "application/octet-stream");
Check("save reads the content from its current position to the end", File.ReadAllBytes(Path.Combine(root, "contract-pos.bin")).AsSpan().SequenceEqual(bytes.AsSpan(1000)));
Check("save does not dispose the caller's content stream", source.CanRead && source.Position == bytes.Length);
var held = await storage.OpenReadAsync("contract-pos.bin");
var deleteWhileOpen = await Catch(() => storage.DeleteAsync("contract-pos.bin"));
Check("deleting a file that a reader still has open fails with PhotoStorageException (not a raw IOException)", deleteWhileOpen is PhotoStorageException, deleteWhileOpen?.GetType().Name ?? "no error");
Check("... and the file is still there", File.Exists(Path.Combine(root, "contract-pos.bin")));
await held!.DisposeAsync();
await storage.DeleteAsync("contract-pos.bin");
Check("after the caller disposed the read stream, the file can be deleted", !File.Exists(Path.Combine(root, "contract-pos.bin")));

// --- missing files
Check("reading a missing file returns null", await storage.OpenReadAsync("contract-missing.bin") is null);
Check("deleting a missing file does nothing (no error)", await Catch(() => storage.DeleteAsync("contract-missing.bin")) is null);
await storage.SaveAsync("contract-b.bin", new MemoryStream([1, 2, 3]), "application/octet-stream");
await storage.DeleteAsync("contract-b.bin");
Check("delete removes an existing file", !File.Exists(Path.Combine(root, "contract-b.bin")));
Check("deleting it a second time does nothing", await Catch(() => storage.DeleteAsync("contract-b.bin")) is null);
var (missingRootApp, missingRootStorage) = NewStorage(Path.Combine(uploadsDir, "contract-never-created"));
Check("reading from a storage folder that does not exist yet returns null", await missingRootStorage.OpenReadAsync("x.png") is null);
Check("... and deleting there does nothing", await Catch(() => missingRootStorage.DeleteAsync("x.png")) is null);
Check("... and neither created the folder", !Directory.Exists(Path.Combine(uploadsDir, "contract-never-created")));

// --- collisions: never overwrite
var collision = await Catch(() => storage.SaveAsync("contract-a.bin", new MemoryStream([9, 9, 9]), "application/octet-stream"));
Check("saving over an existing key throws PhotoFileAlreadyExistsException (a PhotoStorageException)", collision is PhotoFileAlreadyExistsException and PhotoStorageException, collision?.GetType().Name ?? "no error");
Check("... and the existing file is unchanged", File.ReadAllBytes(Path.Combine(root, "contract-a.bin")).AsSpan().SequenceEqual(bytes));
Directory.CreateDirectory(Path.Combine(root, "contract-folder"));
Check("saving over an existing folder name is also refused as 'already exists'",
    await Catch(() => storage.SaveAsync("contract-folder", new MemoryStream([1]), "application/octet-stream")) is PhotoFileAlreadyExistsException);
var folderCollision = await Catch(() => storage.SaveAsync("contract-folder", new MemoryStream([1]), "application/octet-stream"));
Check("... the folder collision keeps the original exception inside (UnauthorizedAccessException on Windows) and the folder stays",
    folderCollision is PhotoFileAlreadyExistsException { InnerException: UnauthorizedAccessException or IOException } && Directory.Exists(Path.Combine(root, "contract-folder")),
    folderCollision?.InnerException?.GetType().Name ?? "no inner exception");

// --- a permission failure on a name that does NOT exist is a storage failure, never a collision.
//     Only inside this suite's own folder: a new folder where creating files is denied to the current user.
var deniedRoot = Path.Combine(uploadsDir, "contract-denied");
Directory.CreateDirectory(deniedRoot);
var sid = OperatingSystem.IsWindows() ? System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value : null;
async Task<int> Icacls(string arguments)
{
    var icacls = Process.Start(new ProcessStartInfo("icacls.exe", arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
    await icacls.WaitForExitAsync();
    return icacls.ExitCode;
}
if (sid is not null && await Icacls($"\"{deniedRoot}\" /deny *{sid}:(WD)") == 0)
{
    try
    {
        var (deniedApp, deniedStorage) = NewStorage(deniedRoot);
        var denied = await Catch(() => deniedStorage.SaveAsync("not-there.bin", new MemoryStream([1]), "application/octet-stream"));
        Check("permission denied on a new name: PhotoStorageException, NOT PhotoFileAlreadyExistsException",
            denied is PhotoStorageException && denied is not PhotoFileAlreadyExistsException && denied.InnerException is UnauthorizedAccessException,
            $"{denied?.GetType().Name} / {denied?.InnerException?.GetType().Name}");
        Check("... and the message sent onwards is the general one (no file system path)", denied?.Message == "A photo file could not be created in storage.", denied?.Message ?? "");
        Check("... and nothing was created", Directory.GetFileSystemEntries(deniedRoot).Length == 0);
    }
    finally
    {
        var removed = await Icacls($"\"{deniedRoot}\" /remove:d *{sid}");
        Check("the test-only deny entry was removed again from the test folder", removed == 0);
    }
}
else
{
    Skip("permission failure classification", "icacls could not add a deny entry to the test folder");
}

// --- invalid keys are refused by every operation, before anything is touched
Entries(root, out var rootBefore); Entries(uploadsDir, out var uploadsBefore);
var invalidForOps = new[] { "../escape.bin", "..\\escape.bin", "sub/escape.bin", "C:\\escape.bin", "escape.bin:stream", "CON", "escape.bin.", "" };
foreach (var key in invalidForOps)
{
    var shown = key == "" ? "(empty)" : key;
    Check($"read refuses invalid key {shown} with InvalidPhotoKeyException", await Catch(() => storage.OpenReadAsync(key)) is InvalidPhotoKeyException);
    Check($"save refuses invalid key {shown} with InvalidPhotoKeyException", await Catch(() => storage.SaveAsync(key, new MemoryStream([1]), "application/octet-stream")) is InvalidPhotoKeyException);
    Check($"delete refuses invalid key {shown} with InvalidPhotoKeyException", await Catch(() => storage.DeleteAsync(key)) is InvalidPhotoKeyException);
}
Entries(root, out var rootAfter); Entries(uploadsDir, out var uploadsAfter);
Check("the refused keys created nothing, neither in the storage folder nor next to it",
    rootBefore.Order().SequenceEqual(rootAfter.Order()) && uploadsBefore.Order().SequenceEqual(uploadsAfter.Order()));

// --- cancellation is reported as cancellation, never as a storage failure
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    Check("read with a cancelled token throws OperationCanceledException", await Catch(() => storage.OpenReadAsync("contract-a.bin", cancelled.Token)) is OperationCanceledException);
    var saveCancelled = await Catch(() => storage.SaveAsync("contract-c.bin", new MemoryStream(bytes), "application/octet-stream", cancelled.Token));
    Check("save with a cancelled token throws OperationCanceledException (not PhotoStorageException)", saveCancelled is OperationCanceledException, saveCancelled?.GetType().Name ?? "no error");
    Check("... and creates no file", !File.Exists(Path.Combine(root, "contract-c.bin")));
    Check("delete with a cancelled token throws OperationCanceledException and keeps the file",
        await Catch(() => storage.DeleteAsync("contract-a.bin", cancelled.Token)) is OperationCanceledException && File.Exists(Path.Combine(root, "contract-a.bin")));
}
using (var midway = new CancellationTokenSource())
{
    var cancelling = new ProbeStream(bytes, afterBytes: 100_000, onReached: midway.Cancel);
    var midCancel = await Catch(() => storage.SaveAsync("contract-d.bin", cancelling, "application/octet-stream", midway.Token));
    Check("cancellation in the middle of a save throws OperationCanceledException", midCancel is OperationCanceledException, midCancel?.GetType().Name ?? "no error");
    Check("... and the partly written file was removed", !File.Exists(Path.Combine(root, "contract-d.bin")));
    Check("... and the content stream was not disposed by the storage", !cancelling.WasDisposed);
}

// --- other failures become PhotoStorageException
var broken = new ProbeStream(bytes, afterBytes: 50_000, onReached: null, failWithIOException: true);
var brokenSave = await Catch(() => storage.SaveAsync("contract-e.bin", broken, "application/octet-stream"));
Check("a read error of the content during save becomes PhotoStorageException", brokenSave is PhotoStorageException && brokenSave.InnerException is IOException, brokenSave?.GetType().Name ?? "no error");
Check("... and the partly written file was removed", !File.Exists(Path.Combine(root, "contract-e.bin")));
Check("reading a stored entry that is a folder fails with PhotoStorageException", await Catch(() => storage.OpenReadAsync("contract-folder")) is PhotoStorageException);
Check("deleting a stored entry that is a folder fails with PhotoStorageException and keeps it",
    await Catch(() => storage.DeleteAsync("contract-folder")) is PhotoStorageException && Directory.Exists(Path.Combine(root, "contract-folder")));
// Step 9B.3: an existing file as RootPath is now refused when the storage is created (startup; covered by
// storage-config-harness). The runtime case remains: the storage is created for a folder that does not exist yet,
// and only afterwards a file appears at that path, so the folder cannot be created at the first save.
var rootIsFile = Path.Combine(uploadsDir, "contract-root-is-a-file");
var (fileRootApp, fileRootStorage) = NewStorage(rootIsFile);
Check("the storage is created for a root folder that does not exist yet (nothing is written at creation)", fileRootStorage is LocalPhotoStorage && !Path.Exists(rootIsFile));
File.WriteAllBytes(rootIsFile, [1]);
Check("saving when the storage folder cannot be created (a file is in the way) fails with PhotoStorageException",
    await Catch(() => fileRootStorage.SaveAsync("x.bin", new MemoryStream([1]), "application/octet-stream")) is PhotoStorageException { } rootErr && rootErr is not PhotoFileAlreadyExistsException);
Check("... and the file that is in the way is unchanged", File.Exists(rootIsFile) && File.ReadAllBytes(rootIsFile).SequenceEqual(new byte[] { 1 }));

// --- root path configuration
var (slashApp, slashStorage) = NewStorage(root + Path.DirectorySeparatorChar);
await using (var viaSlash = await slashStorage.OpenReadAsync("contract-a.bin"))
{
    Check("a root path with a trailing separator means the same folder", viaSlash is not null);
}
var (relativeApp, relativeStorage) = NewStorage("contract-store");
await using (var viaRelative = await relativeStorage.OpenReadAsync("contract-a.bin"))
{
    Check("a relative root path starts at the content root (unchanged behaviour)", viaRelative is not null);
}

// --- links and junctions are never followed
var outside = Path.Combine(uploadsDir, "link-target");
Directory.CreateDirectory(outside);
var secret = Path.Combine(outside, "secret.bin");
File.WriteAllBytes(secret, [4, 2]);
var junction = Path.Combine(root, "contract-junction");
var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{outside}\"") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
await mklink.WaitForExitAsync();
if (mklink.ExitCode == 0 && File.GetAttributes(junction).HasFlag(FileAttributes.ReparsePoint))
{
    Check("reading a junction in the storage folder is refused (PhotoStorageException)", await Catch(() => storage.OpenReadAsync("contract-junction")) is PhotoStorageException);
    Check("deleting a junction in the storage folder is refused (PhotoStorageException)", await Catch(() => storage.DeleteAsync("contract-junction")) is PhotoStorageException);
    Check("saving over a junction name is refused as 'already exists'", await Catch(() => storage.SaveAsync("contract-junction", new MemoryStream([1]), "application/octet-stream")) is PhotoFileAlreadyExistsException);
    Check("the junction's target folder and its file are untouched", File.ReadAllBytes(secret).SequenceEqual(new byte[] { 4, 2 }) && Directory.GetFileSystemEntries(outside).Length == 1);
    Directory.Delete(junction);   // removes only the junction itself, never the target folder
    Check("the test junction was removed again (only the link; the target stays)", !Path.Exists(junction) && File.Exists(secret));
}
else
{
    Skip("junction checks", "mklink /J was not possible here");
}
var link = Path.Combine(root, "contract-link.bin");
try
{
    File.CreateSymbolicLink(link, secret);
    Check("reading a file symbolic link in the storage folder is refused", await Catch(() => storage.OpenReadAsync("contract-link.bin")) is PhotoStorageException);
    Check("deleting a file symbolic link is refused and the link target stays", await Catch(() => storage.DeleteAsync("contract-link.bin")) is PhotoStorageException && File.Exists(secret));
    Check("saving over a file symbolic link is refused as 'already exists' (nothing is written through the link)",
        await Catch(() => storage.SaveAsync("contract-link.bin", new MemoryStream([7, 7, 7]), "application/octet-stream")) is PhotoFileAlreadyExistsException);
    Check("the symbolic link's target file outside the storage folder is unchanged", File.ReadAllBytes(secret).SequenceEqual(new byte[] { 4, 2 }));
    File.Delete(link);   // removes only the link
}
catch (Exception exception) when (exception is UnauthorizedAccessException or IOException)
{
    Skip("file symbolic link checks (read, overwrite, delete)", $"File.CreateSymbolicLink failed: {exception.GetType().Name}: {exception.Message.Trim()} (Windows needs Developer Mode or administrator rights for symbolic links)");
}

// --- concurrent saves with the same key: exactly one wins, nobody overwrites anybody
var racers = Enumerable.Range(0, 8).Select(i => RandomNumberGenerator.GetBytes(200_000 + i)).ToArray();
using (var go = new ManualResetEventSlim(false))
{
    var tasks = racers.Select((content, i) => Task.Run(async () => { go.Wait(); return await Catch(() => storage.SaveAsync("contract-race.bin", new MemoryStream(content), "application/octet-stream")); })).ToArray();
    go.Set();
    var outcomes = await Task.WhenAll(tasks);
    var winners = outcomes.Select((e, i) => (e, i)).Where(x => x.e is null).Select(x => x.i).ToList();
    Check("8 simultaneous saves of the same key: exactly one succeeds", winners.Count == 1, string.Join(",", outcomes.Select(e => e?.GetType().Name ?? "ok")));
    Check("... the other 7 get PhotoFileAlreadyExistsException", outcomes.Count(e => e is PhotoFileAlreadyExistsException) == 7);
    Check("... and the stored file is exactly the winner's content (no mixing, no overwrite, no removal by a loser)",
        winners.Count == 1 && File.ReadAllBytes(Path.Combine(root, "contract-race.bin")).AsSpan().SequenceEqual(racers[winners[0]]));
}
Check("after all the failed and refused saves, the first saved file is still unchanged", File.ReadAllBytes(Path.Combine(root, "contract-a.bin")).AsSpan().SequenceEqual(bytes));

// --- a storage root that is itself a junction. The application uses the configured folder as it is (as before
//     Step 9B.2): files go to the junction's target, keys still cannot leave it, and links inside it are refused.
//     The test environment never allows this: its guards refuse an uploads folder that is (or passes through) a link.
var junctionRootTarget = Path.Combine(uploadsDir, "junction-root-target");
Directory.CreateDirectory(junctionRootTarget);
var junctionRoot = Path.Combine(uploadsDir, "junction-root");
var mkRoot = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionRoot}\" \"{junctionRootTarget}\"") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
await mkRoot.WaitForExitAsync();
if (mkRoot.ExitCode == 0 && File.GetAttributes(junctionRoot).HasFlag(FileAttributes.ReparsePoint))
{
    var (junctionApp, junctionStorage) = NewStorage(junctionRoot);
    await junctionStorage.SaveAsync("through-junction.bin", new MemoryStream([5, 5]), "application/octet-stream");
    Check("a junction as storage root: a save lands inside the junction's own target folder only",
        File.Exists(Path.Combine(junctionRootTarget, "through-junction.bin")) && Directory.GetFileSystemEntries(junctionRootTarget).Length == 1);
    Check("a junction as storage root: traversal keys are still refused there",
        await Catch(() => junctionStorage.OpenReadAsync("../contract-store/contract-a.bin")) is InvalidPhotoKeyException);
    var tempAsJunction = await Catch(() => { NewStorage(root, junctionRoot).App.Services.GetRequiredService<UploadTempFolder>(); return Task.CompletedTask; });
    Check("a junction as upload temp folder is refused at startup", tempAsJunction is InvalidOperationException { Message: var m } && m.Contains("junction"), tempAsJunction?.Message ?? "no error");
    var intoStorage = Path.Combine(uploadsDir, "temp-junction-into-storage");
    var mkInto = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{intoStorage}\" \"{root}\"") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
    await mkInto.WaitForExitAsync();
    var tempIntoStorage = await Catch(() => { NewStorage(root, intoStorage).App.Services.GetRequiredService<UploadTempFolder>(); return Task.CompletedTask; });
    Check("a temp folder junction whose path looks different but leads into the storage folder is refused", tempIntoStorage is InvalidOperationException);
    Directory.Delete(intoStorage);    // only the junction
    Directory.Delete(junctionRoot);   // only the junction
    Check("the test junctions were removed again; their targets stay", !Path.Exists(intoStorage) && !Path.Exists(junctionRoot) && Directory.Exists(root) && Directory.Exists(junctionRootTarget));
}
else
{
    Skip("junction storage root and junction temp folder checks", $"mklink /J exited with {mkRoot.ExitCode}");
}

// --- the upload temp folder
var tempInside = await Catch(() => { NewStorage(root, Path.Combine(root, "tmp")).App.Services.GetRequiredService<UploadTempFolder>(); return Task.CompletedTask; });
Check("an upload temp folder inside the storage folder is refused at startup", tempInside is InvalidOperationException, tempInside?.GetType().Name ?? "no error");
var tempSame = await Catch(() => { NewStorage(root, root).App.Services.GetRequiredService<UploadTempFolder>(); return Task.CompletedTask; });
Check("the storage folder itself as upload temp folder is refused", tempSame is InvalidOperationException);
var tempFolder = NewStorage(root, tempDir).App.Services.GetRequiredService<UploadTempFolder>();
string firstName, secondName;
await using (var t1 = tempFolder.CreateFile())
await using (var t2 = tempFolder.CreateFile())
{
    firstName = t1.Name; secondName = t2.Name;
    Check("temporary files get different random names inside the temp folder",
        firstName != secondName && Path.GetDirectoryName(firstName) == tempDir && Path.GetDirectoryName(secondName) == tempDir && t1.CanSeek && t1.CanRead && t1.CanWrite);
}
Check("temporary files are deleted when they are disposed", !File.Exists(firstName) && !File.Exists(secondName));
var tempOnError = await Catch(async () => { await using var t = tempFolder.CreateFile(); firstName = t.Name; await t.WriteAsync(bytes); throw new InvalidOperationException("boom"); });
Check("a temporary file is also deleted when an error leaves its block", tempOnError is InvalidOperationException && !File.Exists(firstName));

// =====================================================================================
Console.WriteLine("\n== Part 3: upload cleanup after failures (disposable database)");

async Task<string> Sql(string query)
{
    await using var c = new NpgsqlConnection(cs); await c.OpenAsync();
    await using var cmd = new NpgsqlCommand(query, c);
    return Convert.ToString(await cmd.ExecuteScalarAsync()) ?? "";
}
Check("connected to the disposable database", await Sql("SELECT current_database()") == "photoapp_regression_test");

var dbFailures = new DbFailures(cs);
var commitHooks = new CommitHooks();
var flakyObserver = new FlakyObserver();
var faulty = new FaultyStorage();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Path.GetDirectoryName(uploadsDir)! });
builder.Configuration["PhotoStorage:RootPath"] = uploadsDir;
builder.Configuration["PhotoUpload:TempPath"] = tempDir;
builder.Configuration["Storage:Provider"] = "Local";   // Step 9B.3: Local selected explicitly
builder.Logging.ClearProviders();
builder.Logging.AddProvider(logs);
builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(cs).AddInterceptors(dbFailures, commitHooks));
builder.Services.AddSingleton<ISubscriptionStrategy, FreeStrategy>();
builder.Services.AddSingleton<ISubscriptionStrategy, ProStrategy>();
builder.Services.AddSingleton<ISubscriptionStrategy, GoldStrategy>();
builder.Services.AddScoped<SubscriptionService>();
builder.Services.AddScoped<PhotoUploadService>();
builder.Services.AddScoped<HashtagService>();
builder.Services.AddSingleton<ImageProcessor>();
builder.Services.AddPhotoStorage(builder.Configuration);
builder.Services.AddSingleton<UploadTempFolder>();
// The upload gets the test wrapper as writer and deleter; it passes everything on to the real LocalPhotoStorage.
builder.Services.AddSingleton<IPhotoFileWriter>(faulty);
builder.Services.AddSingleton<IPhotoFileDeleter>(faulty);
builder.Services.AddScoped<IActivityObserver, DatabaseActivityObserver>();
builder.Services.AddSingleton<IActivityObserver>(flakyObserver);   // fails on request (commit-boundary check S12)
builder.Services.AddScoped<ActivityPublisher>();
var app = builder.Build();
faulty.Inner = (LocalPhotoStorage)app.Services.GetRequiredService<IPhotoStorage>();
faulty.Root = uploadsDir;

async Task<string> NewUser(string name)
{
    var id = Guid.NewGuid().ToString();
    await Sql($"""
        INSERT INTO "AspNetUsers" ("Id","UserName","NormalizedUserName","Email","NormalizedEmail","EmailConfirmed","PhoneNumberConfirmed","TwoFactorEnabled","LockoutEnabled","AccessFailedCount","CurrentPackage")
        VALUES ('{id}','{name}@test.local','{name.ToUpperInvariant()}@TEST.LOCAL','{name}@test.local','{name.ToUpperInvariant()}@TEST.LOCAL',false,false,false,true,0,'GOLD')
        """);
    return id;
}

var imageBytes = await File.ReadAllBytesAsync(image);

// One upload with the current test settings. Returns what changed: new files in the storage folder, rows, history.
async Task<(PhotoUploadResult Result, List<string> NewFiles, int Photos, int History, bool TempEmpty)> Upload(string userId, CancellationToken token = default, byte[]? content = null)
{
    var filesBefore = Directory.GetFiles(uploadsDir).Select(Path.GetFileName).ToHashSet();
    faulty.Saved.Clear(); faulty.Deleted.Clear();
    var data = content ?? imageBytes;
    var file = new FormFile(new MemoryStream(data), 0, data.Length, "File", "patches.png");
    PhotoUploadResult result;
    await using (var scope = app.Services.CreateAsyncScope())
    {
        result = await scope.ServiceProvider.GetRequiredService<PhotoUploadService>().UploadAsync(userId, "storage", new PhotoUploadRequest { File = file, Description = "storage harness" }, token);
    }
    var newFiles = Directory.GetFiles(uploadsDir).Select(Path.GetFileName).Where(f => !filesBefore.Contains(f)).Select(f => f!).Order().ToList();
    var photos = int.Parse(await Sql($"""SELECT count(*) FROM "Photos" WHERE "OwnerId"='{userId}'"""));
    var history = int.Parse(await Sql($"""SELECT count(*) FROM "UploadHistories" WHERE "UserId"='{userId}'"""));
    return (result, newFiles, photos, history, !Directory.EnumerateFileSystemEntries(tempDir).Any());
}
void Reset()
{
    faulty.FailSave = null; faulty.CollideOn = null; faulty.CancelOnSave = null; faulty.CancelAfterSave = null; faulty.Cancel = null; faulty.FailDelete = false;
    dbFailures.FailPhotoInsert = false; dbFailures.MakeDueAtLockFor = null; commitHooks.CancelAfterCommit = null; flakyObserver.Fail = false;
}
bool IsThumb(string key) => key.EndsWith("_thumb.jpg");

// S0: success, as a reference for the failure cases.
var u0 = await NewUser("storage-ok");
var ok = await Upload(u0);
var okKey = await Sql($"""SELECT "StoredFilePath" FROM "Photos" WHERE "OwnerId"='{u0}'""");
var okSize = await Sql($"""SELECT "StoredFileSizeBytes" FROM "Photos" WHERE "OwnerId"='{u0}'""");
Check("success: 201, one photo row and one upload history row", ok.Result.StatusCode == 201 && ok.Photos == 1 && ok.History == 1, $"{ok.Result.StatusCode} {ok.Result.Error}");
Check("success: exactly the image and its thumbnail were saved, with the usual names",
    ok.NewFiles.SequenceEqual(new[] { okKey, PhotoFileNames.ThumbnailKey(okKey) }.Order()) && Regex.IsMatch(okKey, "^[0-9a-f]{32}\\.png$"), string.Join(",", ok.NewFiles));
Check("success: the stored size is the length of the encoded file", long.Parse(okSize) == new FileInfo(Path.Combine(uploadsDir, okKey)).Length && ok.Result.Photo!.StoredFileSizeBytes == long.Parse(okSize));
Check("success: the thumbnail is a JPG of at most 300 x 300 pixels",
    new ImageMagick.MagickImageInfo(Path.Combine(uploadsDir, PhotoFileNames.ThumbnailKey(okKey))) is { Format: ImageMagick.MagickFormat.Jpeg or ImageMagick.MagickFormat.Jpg, Width: <= 300, Height: <= 300 });
Check("success: no temporary file is left", ok.TempEmpty);

// S1: saving the image fails.
Reset(); faulty.FailSave = key => !IsThumb(key);
var u1 = await NewUser("storage-fail-image");
var s1 = await Upload(u1);
Check("image save fails: 500 with the usual message", s1.Result.StatusCode == 500 && s1.Result.Error == "The photo could not be saved. Please try again.", $"{s1.Result.StatusCode} {s1.Result.Error}");
Check("image save fails: no file, no photo row, no upload history (quota unchanged)", s1.NewFiles.Count == 0 && s1.Photos == 0 && s1.History == 0);
Check("image save fails: nothing was deleted, because this upload created nothing", faulty.Deleted.Count == 0, string.Join(",", faulty.Deleted));
Check("image save fails: no temporary file is left", s1.TempEmpty);

// S2: saving the thumbnail fails.
Reset(); faulty.FailSave = IsThumb;
var u2 = await NewUser("storage-fail-thumb");
var s2 = await Upload(u2);
Check("thumbnail save fails: 500, no file left, no row, no history", s2.Result.StatusCode == 500 && s2.NewFiles.Count == 0 && s2.Photos == 0 && s2.History == 0, string.Join(",", s2.NewFiles));
Check("thumbnail save fails: only the image this upload saved was deleted", faulty.Deleted.Count == 1 && faulty.Saved.SequenceEqual(faulty.Deleted) && !IsThumb(faulty.Deleted[0]));
Check("thumbnail save fails: no temporary file is left", s2.TempEmpty);

// S3: the database fails after both files were saved.
Reset(); dbFailures.FailPhotoInsert = true;
var u3 = await NewUser("storage-fail-db");
var s3 = await Upload(u3);
Check("database fails after the files were saved: 500, both files removed, no row, no history",
    s3.Result.StatusCode == 500 && s3.NewFiles.Count == 0 && s3.Photos == 0 && s3.History == 0 && dbFailures.Failed, $"{s3.Result.StatusCode} {string.Join(",", s3.NewFiles)}");
Check("database fails: thumbnail deleted first, then the image (exactly the two saved files)",
    faulty.Deleted.Count == 2 && IsThumb(faulty.Deleted[0]) && faulty.Deleted.Order().SequenceEqual(faulty.Saved.Order()));
Check("database fails: no temporary file is left", s3.TempEmpty);

// S4: the request is cancelled while the thumbnail is being saved.
Reset();
using (var cts = new CancellationTokenSource())
{
    faulty.CancelOnSave = IsThumb; faulty.Cancel = cts;
    var u4 = await NewUser("storage-cancel");
    var s4 = await Upload(u4, cts.Token);
    Check("cancelled during the thumbnail save: 499 'The upload was cancelled.'", s4.Result.StatusCode == 499 && s4.Result.Error == "The upload was cancelled.", $"{s4.Result.StatusCode} {s4.Result.Error}");
    Check("cancelled: the image saved before was still deleted (cleanup does not use the cancelled token)", s4.NewFiles.Count == 0 && faulty.Deleted.Count == 1 && !IsThumb(faulty.Deleted[0]));
    Check("cancelled: no row, no history, no temporary file", s4.Photos == 0 && s4.History == 0 && s4.TempEmpty);
}

// S5: the request was already cancelled.
Reset();
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    var u5 = await NewUser("storage-precancelled");
    var s5 = await Upload(u5, cancelled.Token);
    Check("already cancelled: 499, nothing saved, nothing deleted, no row, no temporary file",
        s5.Result.StatusCode == 499 && faulty.Saved.Count == 0 && faulty.Deleted.Count == 0 && s5.NewFiles.Count == 0 && s5.Photos == 0 && s5.TempEmpty);
}

// S6: the cleanup itself fails (storage unavailable), after a database failure.
Reset(); dbFailures.FailPhotoInsert = true; faulty.FailDelete = true;
logs.Clear();
var u6 = await NewUser("storage-cleanup-fails");
var s6 = await Upload(u6);
Check("cleanup fails: the answer is still the ORIGINAL failure (500, usual message), not the cleanup error",
    s6.Result.StatusCode == 500 && s6.Result.Error == "The photo could not be saved. Please try again.", $"{s6.Result.StatusCode} {s6.Result.Error}");
Check("cleanup fails: both deletions were attempted", faulty.Deleted.Count == 2);
Check("cleanup fails: the two files stay as logged leftovers (documented limitation), no row, no history",
    s6.NewFiles.Count == 2 && s6.Photos == 0 && s6.History == 0 && logs.Count(m => m.Contains("could not be deleted and was left in storage")) == 2);
Check("cleanup fails: no temporary file is left", s6.TempEmpty);

// S7: the new image key already exists (a collision): the existing file must never be deleted.
Reset(); faulty.CollideOn = key => !IsThumb(key);
var u7 = await NewUser("storage-collide-image");
var s7 = await Upload(u7);
var planted7 = faulty.Planted;
Check("image key collision: 500, no row, no history", s7.Result.StatusCode == 500 && s7.Photos == 0 && s7.History == 0);
Check("image key collision: the existing file is kept unchanged and nothing was deleted",
    planted7 is not null && File.ReadAllBytes(Path.Combine(uploadsDir, planted7)).SequenceEqual(FaultyStorage.PreexistingBytes) && faulty.Deleted.Count == 0 && s7.NewFiles.SequenceEqual(new[] { planted7 }));
Check("image key collision: no temporary file is left", s7.TempEmpty);

// S8: the thumbnail key already exists.
Reset(); faulty.CollideOn = IsThumb;
var u8 = await NewUser("storage-collide-thumb");
var s8 = await Upload(u8);
var planted8 = faulty.Planted;
Check("thumbnail key collision: 500; the image this upload saved was deleted, the existing thumbnail was kept",
    s8.Result.StatusCode == 500 && planted8 is not null && File.ReadAllBytes(Path.Combine(uploadsDir, planted8)).SequenceEqual(FaultyStorage.PreexistingBytes)
    && faulty.Deleted.Count == 1 && !IsThumb(faulty.Deleted[0]) && s8.NewFiles.SequenceEqual(new[] { planted8 }), string.Join(",", s8.NewFiles));
Check("thumbnail key collision: no row, no history, no temporary file", s8.Photos == 0 && s8.History == 0 && s8.TempEmpty);

// S9: an invalid image never reaches the storage.
Reset();
var u9 = await NewUser("storage-invalid");
var s9 = await Upload(u9, content: "this is not an image"u8.ToArray());
Check("invalid image: 400, nothing saved, no row, no temporary file",
    s9.Result.StatusCode == 400 && faulty.Saved.Count == 0 && s9.NewFiles.Count == 0 && s9.Photos == 0 && s9.TempEmpty, $"{s9.Result.StatusCode} {s9.Result.Error}");

// S10: cancelled after BOTH files were saved, but before the database transaction started.
Reset();
using (var cts = new CancellationTokenSource())
{
    faulty.CancelAfterSave = IsThumb; faulty.Cancel = cts;
    var u10 = await NewUser("storage-cancel-after-writes");
    var s10 = await Upload(u10, cts.Token);
    Check("cancelled after both writes, before the commit: 499", s10.Result.StatusCode == 499, $"{s10.Result.StatusCode} {s10.Result.Error}");
    Check("... both saved files were deleted (thumbnail first), no row, no history, no temporary file",
        s10.NewFiles.Count == 0 && faulty.Saved.Count == 2 && faulty.Deleted.Count == 2 && IsThumb(faulty.Deleted[0]) && s10.Photos == 0 && s10.History == 0 && s10.TempEmpty);
}

// S11: the commit boundary. The token is cancelled right AFTER the database COMMIT succeeded.
Reset();
using (var cts = new CancellationTokenSource())
{
    commitHooks.CancelAfterCommit = cts;
    var u11 = await NewUser("storage-cancel-after-commit");
    var s11 = await Upload(u11, cts.Token);
    var key11 = await Sql($"""SELECT "StoredFilePath" FROM "Photos" WHERE "OwnerId"='{u11}'""");
    Check("cancelled right after the commit: the hook really ran after a successful commit", commitHooks.Fired && cts.IsCancellationRequested);
    Check("... the upload is still reported as created (201)", s11.Result.StatusCode == 201, $"{s11.Result.StatusCode} {s11.Result.Error}");
    Check("... the committed photo keeps BOTH its files; nothing was deleted",
        faulty.Deleted.Count == 0 && s11.NewFiles.SequenceEqual(new[] { key11, PhotoFileNames.ThumbnailKey(key11) }.Order()));
    Check("... one photo row and one upload history row", s11.Photos == 1 && s11.History == 1);
}

// S12: a package activation is published only after the commit; an activity observer that fails at that moment
// must not undo anything (the publisher isolates observers, and compensation is over once the commit succeeded).
Reset();
var u12 = await NewUser("storage-observer-after-commit");
await Sql($"""UPDATE "AspNetUsers" SET "CurrentPackage"='FREE', "PendingPackage"='PRO', "PendingPackageEffectiveAtUtc"=now() + interval '1 day' WHERE "Id"='{u12}'""");
dbFailures.MakeDueAtLockFor = u12;   // becomes due while the upload holds the user lock, i.e. inside the transaction
flakyObserver.Fail = true;
var s12 = await Upload(u12);
Check("observer fails after the commit: the activation really happened inside the transaction", dbFailures.LockHookFired && flakyObserver.FailedCalls > 0, $"hook {dbFailures.LockHookFired}, observer failures {flakyObserver.FailedCalls}");
Check("... the upload is 201, its two files are kept, nothing was deleted", s12.Result.StatusCode == 201 && s12.NewFiles.Count == 2 && faulty.Deleted.Count == 0, $"{s12.Result.StatusCode} {s12.Result.Error}");
Check("... the package is PRO with nothing pending, one photo, one upload history row",
    await Sql($"""SELECT "CurrentPackage" || '|' || coalesce("PendingPackage",'') FROM "AspNetUsers" WHERE "Id"='{u12}'""") == "PRO|" && s12.Photos == 1 && s12.History == 1);
Check("... the other observer still recorded the activation in ActivityLogs",
    await Sql($"""SELECT count(*) FROM "ActivityLogs" WHERE "Action"='{ActivityActions.SubscriptionPackageActivated}' AND "TargetId"='{u12}'""") == "1");
Check("... no temporary file is left", s12.TempEmpty);

// After all the failures, the same users can still upload normally (no quota was used up by the failures).
Reset();
var again = await Upload(u3);
Check("after the failures, a normal upload works for the same user and is their first photo", again.Result.StatusCode == 201 && again.Photos == 1 && again.History == 1);

// The seeded fixture files of the existing photos 2-6 are still read through the storage interface.
var reader = app.Services.GetRequiredService<IPhotoFileReader>();
foreach (var seed in new[] { "seed-2.png", "seed-3.jpg", "seed-4.bmp", "seed-5.png", "seed-6.jpg", "seed-2_thumb.jpg" })
{
    await using var s = await reader.OpenReadAsync(seed);
    Check($"existing fixture file {seed} is readable byte for byte", s is not null && await ReadAll(s) is var b && b.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(uploadsDir, seed))));
}
Check("the temp folder is empty at the end", !Directory.EnumerateFileSystemEntries(tempDir).Any());

// =====================================================================================
Console.WriteLine("\n== Part 4: HTTP responses of the real controllers (in-process server on 127.0.0.1, disposable database)");
const string Frontend = "http://localhost:5173";
var httpReader = new HttpReader { Inner = (LocalPhotoStorage)app.Services.GetRequiredService<IPhotoStorage>() };
var httpWriter = new HttpWriter { Inner = httpReader.Inner };
var web = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production", ContentRootPath = Path.GetDirectoryName(uploadsDir)! });
web.Configuration.Sources.Clear();
web.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    ["ExternalAuth:Enabled"] = "false",          // no Google or GitHub, no client secrets needed or read
    ["PhotoStorage:RootPath"] = uploadsDir,      // only the verified folder inside tests/output
    ["PhotoUpload:TempPath"] = tempDir,
    ["Storage:Provider"] = "Local",              // Step 9B.3: Local selected explicitly
});
web.Logging.ClearProviders();
web.Logging.AddProvider(logs);
web.WebHost.UseUrls("http://127.0.0.1:0");
web.Services.AddDataProtection().UseEphemeralDataProtectionProvider();   // bearer tokens; no key files are written
web.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(cs));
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
var providers = web.Services.AddPhotoAppAuthentication(web.Configuration, Frontend);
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
web.Services.AddSingleton<ImageProcessor>();
web.Services.AddPhotoStorage(web.Configuration);
web.Services.AddSingleton<UploadTempFolder>();
// Test wrappers around the same LocalPhotoStorage: the reader can simulate an outage and records stream disposal,
// the writer can wait until the client has disconnected.
web.Services.AddSingleton<IPhotoFileReader>(httpReader);
web.Services.AddSingleton<IPhotoFileWriter>(httpWriter);
web.Services.AddSingleton<IPhotoFileDeleter>(httpWriter);
web.Services.AddScoped<IActivityObserver, DatabaseActivityObserver>();
web.Services.AddScoped<ActivityPublisher>();
web.Services.AddControllers().ConfigureApplicationPartManager(manager =>
{
    if (!manager.ApplicationParts.Any(part => part.Name == typeof(PhotoApp.Api.Controllers.PhotosController).Assembly.GetName().Name))
    {
        manager.ApplicationParts.Add(new AssemblyPart(typeof(PhotoApp.Api.Controllers.PhotosController).Assembly));
    }
});
web.Services.AddPhotoAppCors(Frontend);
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
api.MapControllers();
await api.StartAsync();
using var http = new HttpClient { BaseAddress = new Uri(api.Urls.Single()), Timeout = TimeSpan.FromSeconds(60) };
Check("test server listens only on 127.0.0.1 and external sign-in is off (no providers registered)",
    new Uri(api.Urls.Single()).Host == "127.0.0.1" && providers.StartupMessages.Any(m => m.Contains("disabled")));

async Task<(int Status, byte[] Body, HttpResponseMessage Response)> Get(string url, string? range = null)
{
    var request = new HttpRequestMessage(HttpMethod.Get, url);
    if (range is not null) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 9);
    var response = await http.SendAsync(request);
    return ((int)response.StatusCode, await response.Content.ReadAsByteArrayAsync(), response);
}
var activityMark = long.Parse(await Sql("""SELECT coalesce(max("Id"),0) FROM "ActivityLogs" """));
async Task<string> LastActivity(string action, string? target = null, string? userId = null)
{
    for (var i = 0; i < 50; i++)   // the activity is written after the response, so wait for it briefly
    {
        var row = await Sql($"""
            SELECT "StatusCode" || '|' || "IsSuccessful" || '|' || coalesce("Details",'') FROM "ActivityLogs"
            WHERE "Action"='{action}' {(target is null ? "" : $"AND \"TargetId\"='{target}'")} {(userId is null ? "" : $"AND \"UserId\"='{userId}'")} AND "Id" > {activityMark}
            ORDER BY "Id" DESC LIMIT 1
            """);
        if (row != "") return row;
        await Task.Delay(100);
    }
    return "";
}
bool StreamsClosed() { for (var i = 0; i < 50 && httpReader.OpenStreams > 0; i++) Thread.Sleep(50); return httpReader.OpenStreams == 0; }
string Header(HttpResponseMessage r, string name) =>
    r.Headers.TryGetValues(name, out var a) ? string.Join(",", a) : r.Content.Headers.TryGetValues(name, out var b) ? string.Join(",", b) : "";

// --- inline images (was PhysicalFile, now a stream from IPhotoFileReader)
var seed2 = File.ReadAllBytes(Path.Combine(uploadsDir, "seed-2.png"));
var img = await Get("/api/photos/2/image");
Check("image: 200, image/png, the stored bytes exactly", img.Status == 200 && Header(img.Response, "Content-Type") == "image/png" && img.Body.AsSpan().SequenceEqual(seed2), $"{img.Status} {Header(img.Response, "Content-Type")}");
Check("image: Content-Length is the file size", img.Response.Content.Headers.ContentLength == seed2.Length);
Check("image: nosniff, no Content-Disposition (shown inline, not downloaded)", Header(img.Response, "X-Content-Type-Options") == "nosniff" && img.Response.Content.Headers.ContentDisposition is null);
Check("image: no Accept-Ranges and no ETag (the same as PhysicalFile without range processing)", Header(img.Response, "Accept-Ranges") == "" && img.Response.Headers.ETag is null);
Check("image: no Last-Modified any more (the one known difference; provisionally accepted)", img.Response.Content.Headers.LastModified is null);
var ranged = await Get("/api/photos/2/image", range: "bytes=0-9");
Check("image with a Range header: still 200 with the whole file (range requests were not supported before either)",
    ranged.Status == 200 && ranged.Body.AsSpan().SequenceEqual(seed2), $"{ranged.Status} {ranged.Body.Length}");
Check("image: the opened file streams were all closed after the responses", StreamsClosed(), $"{httpReader.OpenStreams} open");
Check("image: activity logged as 200 for photo 2", (await LastActivity(ActivityActions.PhotoImage, "2")).StartsWith("200|true"));

var thumb2 = await Get("/api/photos/2/thumbnail");
Check("thumbnail: 200, image/jpeg, exactly seed-2_thumb.jpg (thumbnail name unchanged)",
    thumb2.Status == 200 && Header(thumb2.Response, "Content-Type") == "image/jpeg" && thumb2.Body.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(uploadsDir, "seed-2_thumb.jpg"))));
var thumb5 = await Get("/api/photos/5/thumbnail");
Check("thumbnail missing (photo 5): falls back to the full image, 200 image/png, exactly seed-5.png",
    thumb5.Status == 200 && Header(thumb5.Response, "Content-Type") == "image/png" && thumb5.Body.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(uploadsDir, "seed-5.png"))));
Check("thumbnail fallback: activity details unchanged", (await LastActivity(ActivityActions.PhotoThumbnail, "5")) == "200|true|No thumbnail file, the full image was sent instead");
Check("legacy text-only photo 1: image 404 and thumbnail 404", (await Get("/api/photos/1/image")).Status == 404 && (await Get("/api/photos/1/thumbnail")).Status == 404);

// --- downloads
var dl = await Get("/api/photos/2/download");
Check("original download: 200, image/png, attachment named seed-two.png, byte-identical",
    dl.Status == 200 && Header(dl.Response, "Content-Type") == "image/png" && dl.Response.Content.Headers.ContentDisposition is { DispositionType: "attachment" } cd && (cd.FileName ?? "").Trim('"') == "seed-two.png" && dl.Body.AsSpan().SequenceEqual(seed2),
    $"{dl.Status} {dl.Response.Content.Headers.ContentDisposition}");
var dl4 = await Get("/api/photos/4/download");
Check("original BMP download: byte-identical, image/bmp, Content-Length is the file size",
    dl4.Status == 200 && Header(dl4.Response, "Content-Type") == "image/bmp" && dl4.Body.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(uploadsDir, "seed-4.bmp"))) && dl4.Response.Content.Headers.ContentLength == dl4.Body.Length);
var processed = await Get("/api/photos/2/download/processed?width=150&format=jpg");
Check("processed download: 200, image/jpeg, attachment seed-two-processed.jpg, a real 150x30 JPG",
    processed.Status == 200 && Header(processed.Response, "Content-Type") == "image/jpeg" && (processed.Response.Content.Headers.ContentDisposition?.FileName ?? "").Trim('"') == "seed-two-processed.jpg"
    && new ImageMagick.MagickImageInfo(processed.Body) is { Width: 150, Height: 30 }, $"{processed.Status}");
Check("downloads: the opened file streams were all closed", StreamsClosed(), $"{httpReader.OpenStreams} open");

// --- a photo whose files are missing (synthetic: uploaded here, then its files removed from the test folder)
var webUser = new ApplicationUser { UserName = "storage-http@test.local", Email = "storage-http@test.local", CurrentPackage = "GOLD" };
await using (var scope = api.Services.CreateAsyncScope())
{
    var created = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().CreateAsync(webUser, "Storage-Harness-1");
    Check("test user for the HTTP checks created", created.Succeeded, string.Join(",", created.Errors.Select(e => e.Code)));
}
var login = await http.PostAsJsonAsync("/api/auth/login", new { email = webUser.Email, password = "Storage-Harness-1" });
var token = (await login.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("accessToken").GetString();
MultipartFormDataContent UploadForm()
{
    var form = new MultipartFormDataContent();
    var file = new ByteArrayContent(imageBytes);
    file.Headers.ContentType = new("image/png");
    form.Add(file, "File", "patches.png");
    form.Add(new StringContent("storage http"), "Description");
    return form;
}
HttpRequestMessage UploadRequest() => new(HttpMethod.Post, "/api/photos/upload") { Content = UploadForm(), Headers = { Authorization = new("Bearer", token) } };
var up = await http.SendAsync(UploadRequest());
var upJson = await up.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
var upId = upJson.GetProperty("id").GetInt32();
var upKey = await Sql($"""SELECT "StoredFilePath" FROM "Photos" WHERE "Id"={upId}""");
Check("upload over HTTP: 201 with Location /api/photos/{id}/image, both files saved, activity 201 successful",
    (int)up.StatusCode == 201 && up.Headers.Location?.ToString() == $"/api/photos/{upId}/image" && File.Exists(Path.Combine(uploadsDir, upKey)) && File.Exists(Path.Combine(uploadsDir, PhotoFileNames.ThumbnailKey(upKey)))
    && (await LastActivity(ActivityActions.PhotoUpload, upId.ToString())).StartsWith("201|true|Stored as PNG"), $"{(int)up.StatusCode}");
Check("uploaded image over HTTP: byte-identical to the stored file", (await Get($"/api/photos/{upId}/image")).Body.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(uploadsDir, upKey))));
File.Delete(Path.Combine(uploadsDir, PhotoFileNames.ThumbnailKey(upKey)));
File.Delete(Path.Combine(uploadsDir, upKey));
Check("files missing: image 404", (await Get($"/api/photos/{upId}/image")).Status == 404);
Check("files missing: thumbnail 404 (no thumbnail, and the fallback is missing too)", (await Get($"/api/photos/{upId}/thumbnail")).Status == 404);
var missingDl = await Get($"/api/photos/{upId}/download");
Check("files missing: download 404 'The photo file was not found.'", missingDl.Status == 404 && System.Text.Encoding.UTF8.GetString(missingDl.Body) == "The photo file was not found.");
Check("files missing: processed download 404", (await Get($"/api/photos/{upId}/download/processed?width=10")).Status == 404);

// --- storage outage: never reported as "not found", and no exception text reaches the client
logs.Clear();
httpReader.Outage = true;
const string Generic = "An unexpected error occurred. Please try again.";
foreach (var url in new[] { "/api/photos/2/image", "/api/photos/2/thumbnail", "/api/photos/5/thumbnail", "/api/photos/2/download", "/api/photos/2/download/processed?width=10" })
{
    var r = await Get(url);
    var text = System.Text.Encoding.UTF8.GetString(r.Body);
    Check($"storage outage: {url} -> 500 with only the general message (not 404, no fallback)", r.Status == 500 && text == Generic, $"{r.Status} {text}");
}
httpReader.Outage = false;
Check("storage outage: logged as 500 in ActivityLogs (image of photo 2)", (await LastActivity(ActivityActions.PhotoImage, "2")).StartsWith("500|false"));
Check("storage outage: the server log has the error; the simulated message never reached a client", logs.Count(m => m.Contains("unhandled exception", StringComparison.OrdinalIgnoreCase)) >= 5);

// --- cancellation: the client disconnects while the upload is being saved
logs.Clear();
var photosBefore = int.Parse(await Sql($"""SELECT count(*) FROM "Photos" WHERE "OwnerId"='{webUser.Id}'"""));
var historyBefore = int.Parse(await Sql($"""SELECT count(*) FROM "UploadHistories" WHERE "UserId"='{webUser.Id}'"""));
var uploadFilesBefore = Directory.GetFiles(uploadsDir).Length;
// Activity baseline taken just before the cancelled request: every activity row with a higher Id comes from a later
// request. Until the follow-up upload below, the cancelled request is the only request sent to this test server.
var cancelMark = long.Parse(await Sql("""SELECT coalesce(max("Id"),0) FROM "ActivityLogs" """));
httpWriter.BlockUntilCancelled = true;
using (var clientCancel = new CancellationTokenSource())
{
    var send = http.SendAsync(UploadRequest(), clientCancel.Token);
    var entered = await Task.WhenAny(httpWriter.Entered.Task, Task.Delay(20_000)) == httpWriter.Entered.Task;
    clientCancel.Cancel();   // the client goes away (the connection is closed)
    var clientError = await Catch(() => send);
    Check("client disconnect during the save: the save had started, and the client received NO response (its request was cancelled)",
        entered && clientError is TaskCanceledException or OperationCanceledException, clientError?.GetType().Name ?? "a response arrived");
}
// Wait for the activity row of THIS request: the row after the baseline (it is written after the request ended).
var cancelledRows = "";
for (var i = 0; i < 100 && cancelledRows == ""; i++)
{
    cancelledRows = await Sql($"""
        SELECT string_agg("Action" || '|' || coalesce("UserId",'') || '|' || "StatusCode" || '|' || "IsSuccessful" || '|' || coalesce("Details",''), ';' ORDER BY "Id")
        FROM "ActivityLogs" WHERE "Id" > {cancelMark}
        """);
    if (cancelledRows == "") await Task.Delay(100);
}
var cancelledRow = cancelledRows.StartsWith($"{ActivityActions.PhotoUpload}|{webUser.Id}|") && !cancelledRows.Contains(';')
    ? cancelledRows[$"{ActivityActions.PhotoUpload}|{webUser.Id}|".Length..] : cancelledRows;
Check("... exactly one activity row was written after the baseline, and it is this user's upload request",
    cancelledRows.StartsWith($"{ActivityActions.PhotoUpload}|{webUser.Id}|") && !cancelledRows.Contains(';'), cancelledRows);
Check("... the server recorded 499 'The upload was cancelled.' as NOT successful (internal record only; nobody received it)",
    cancelledRow == "499|false|The upload was cancelled.", cancelledRow);
Check("... the save saw the request's cancellation (RequestAborted), not a timeout", httpWriter.SawCancellation);
Check("... no photo row, no upload history, no new file, no temporary file",
    int.Parse(await Sql($"""SELECT count(*) FROM "Photos" WHERE "OwnerId"='{webUser.Id}'""")) == photosBefore
    && int.Parse(await Sql($"""SELECT count(*) FROM "UploadHistories" WHERE "UserId"='{webUser.Id}'""")) == historyBefore
    && Directory.GetFiles(uploadsDir).Length == uploadFilesBefore && !Directory.EnumerateFileSystemEntries(tempDir).Any());
Check("... no successful upload activity was recorded for the cancelled request, and no error was logged for it",
    await Sql($"""SELECT count(*) FROM "ActivityLogs" WHERE "Action"='{ActivityActions.PhotoUpload}' AND "UserId"='{webUser.Id}' AND "IsSuccessful" AND "Id" > {activityMark}""") == "1"
    && logs.Count(m => m.Contains("Photo upload failed")) == 0 && logs.Count(m => m.Contains("unhandled exception", StringComparison.OrdinalIgnoreCase)) == 0);
Check("... the cancelled request has no successful upload activity (none after the baseline)",
    await Sql($"""SELECT count(*) FROM "ActivityLogs" WHERE "Action"='{ActivityActions.PhotoUpload}' AND "IsSuccessful" AND "Id" > {cancelMark}""") == "0");
Check("... no quota was used: the upload history count is unchanged and no original, thumbnail or temporary file was added",
    int.Parse(await Sql($"""SELECT count(*) FROM "UploadHistories" WHERE "UserId"='{webUser.Id}'""")) == historyBefore
    && Directory.GetFiles(uploadsDir).Length == uploadFilesBefore
    && !Directory.EnumerateFileSystemEntries(tempDir).Any());
httpWriter.BlockUntilCancelled = false;
var afterCancel = await http.SendAsync(UploadRequest());
Check("after the cancelled upload, the next upload by the same user works (201)", (int)afterCancel.StatusCode == 201);
await api.StopAsync();

Console.WriteLine($"\n{pass} passed, {fail} failed{(skip > 0 ? $", {skip} skipped" : "")}");
return fail == 0 ? 0 : 1;

static async Task<byte[]> ReadAll(Stream s) { var m = new MemoryStream(); await s.CopyToAsync(m); return m.ToArray(); }

// Test wrapper around the real LocalPhotoStorage: fails, collides or cancels on purpose, and records what happened.
class FaultyStorage : IPhotoFileWriter, IPhotoFileDeleter
{
    public static readonly byte[] PreexistingBytes = "an existing file that must never be deleted"u8.ToArray();
    public LocalPhotoStorage Inner = null!;
    public string Root = "";
    public Func<string, bool>? FailSave, CollideOn, CancelOnSave, CancelAfterSave;
    public CancellationTokenSource? Cancel;
    public bool FailDelete;
    public string? Planted;
    public List<string> Saved { get; } = new();
    public List<string> Deleted { get; } = new();

    public async Task SaveAsync(string key, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        if (FailSave?.Invoke(key) == true) throw new PhotoStorageException("simulated storage failure");
        if (CollideOn?.Invoke(key) == true) { File.WriteAllBytes(Path.Combine(Root, key), PreexistingBytes); Planted = key; }
        if (CancelOnSave?.Invoke(key) == true) Cancel!.Cancel();
        await Inner.SaveAsync(key, content, contentType, cancellationToken);
        Saved.Add(key);
        if (CancelAfterSave?.Invoke(key) == true) Cancel!.Cancel();
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        Deleted.Add(key);
        if (FailDelete) throw new PhotoStorageException("simulated storage outage during cleanup");
        await Inner.DeleteAsync(key, cancellationToken);
    }
}

// Part 4: the reader of the test server. Passes everything to LocalPhotoStorage, can simulate an outage, and counts
// the streams it handed out that have not been disposed yet.
class HttpReader : IPhotoFileReader
{
    public LocalPhotoStorage Inner = null!;
    public volatile bool Outage;
    private int _open;
    public int OpenStreams => Volatile.Read(ref _open);
    public async Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default)
    {
        if (Outage) throw new PhotoStorageException("simulated storage outage (test)");
        var stream = await Inner.OpenReadAsync(key, cancellationToken);
        if (stream is null) return null;
        Interlocked.Increment(ref _open);
        return new TrackingStream(stream, () => Interlocked.Decrement(ref _open));
    }
}

// Part 4: the writer/deleter of the test server. Can wait inside the save until the request is cancelled.
class HttpWriter : IPhotoFileWriter, IPhotoFileDeleter
{
    public LocalPhotoStorage Inner = null!;
    public volatile bool BlockUntilCancelled;
    public volatile bool SawCancellation;
    public TaskCompletionSource Entered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async Task SaveAsync(string key, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        if (BlockUntilCancelled)
        {
            Entered.TrySetResult();
            try { await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken); }
            catch (OperationCanceledException) { SawCancellation = true; throw; }
        }
        await Inner.SaveAsync(key, content, contentType, cancellationToken);
    }
    public Task DeleteAsync(string key, CancellationToken cancellationToken = default) => Inner.DeleteAsync(key, cancellationToken);
}

// A read-only stream wrapper that reports when it is disposed.
class TrackingStream(Stream inner, Action onDispose) : Stream
{
    private int _disposed;
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0) { inner.Dispose(); onDispose(); }
        base.Dispose(disposing);
    }
    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) { await inner.DisposeAsync(); onDispose(); }
        await base.DisposeAsync();
    }
}

// A content stream that cancels a token, or fails, after a number of bytes, and records whether it was disposed.
class ProbeStream(byte[] data, int afterBytes, Action? onReached, bool failWithIOException = false) : MemoryStream(data)
{
    public bool WasDisposed { get; private set; }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Position >= afterBytes)
        {
            if (failWithIOException) throw new IOException("simulated read error of the upload content");
            onReached?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
        }
        return await base.ReadAsync(buffer[..Math.Min(buffer.Length, 16_384)], cancellationToken);
    }
    protected override void Dispose(bool disposing) { WasDisposed = true; base.Dispose(disposing); }
}

// Fails the INSERT of the photo row on request, i.e. after both files were saved. Can also make a pending package due
// at the moment the upload locks the user row (inside its transaction), like activation-tests.cs does.
class DbFailures(string cs) : DbCommandInterceptor
{
    public bool FailPhotoInsert;
    public bool Failed;
    public string? MakeDueAtLockFor;
    public bool LockHookFired;
    private void Before(DbCommand command)
    {
        if (MakeDueAtLockFor is not null && command.CommandText.Contains("FOR UPDATE"))
        {
            using var c = new NpgsqlConnection(cs); c.Open();
            using var cmd = new NpgsqlCommand($"""UPDATE "AspNetUsers" SET "PendingPackageEffectiveAtUtc" = now() - interval '1 second' WHERE "Id"='{MakeDueAtLockFor}'""", c);
            cmd.ExecuteNonQuery();
            MakeDueAtLockFor = null;
            LockHookFired = true;
        }
        if (FailPhotoInsert && command.CommandText.Contains("INSERT INTO \"Photos\""))
        {
            Failed = true;
            throw new InvalidOperationException("simulated database failure after the files were saved");
        }
    }
    public override InterceptionResult<int> NonQueryExecuting(DbCommand c, CommandEventData e, InterceptionResult<int> r) { Before(c); return r; }
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<int> r, CancellationToken t = default) { Before(c); return ValueTask.FromResult(r); }
    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r) { Before(c); return r; }
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r, CancellationToken t = default) { Before(c); return ValueTask.FromResult(r); }
}

// Runs right after a database transaction was committed successfully.
class CommitHooks : DbTransactionInterceptor
{
    public CancellationTokenSource? CancelAfterCommit;
    public bool Fired;
    public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        if (CancelAfterCommit is not null) { CancelAfterCommit.Cancel(); Fired = true; CancelAfterCommit = null; }
        return Task.CompletedTask;
    }
}

// An activity observer that throws on request.
class FlakyObserver : IActivityObserver
{
    public bool Fail;
    public int FailedCalls;
    public Task OnActivityAsync(PhotoApp.Api.Activity.ActivityEvent activity)
    {
        if (!Fail) return Task.CompletedTask;
        Interlocked.Increment(ref FailedCalls);
        throw new InvalidOperationException("observer failure after the commit (test)");
    }
}

// Collects log messages (only the formatted text) so the checks can see the leftover warnings.
class CapturedLogs : ILoggerProvider
{
    private readonly List<string> _messages = new();
    public void Clear() { lock (_messages) _messages.Clear(); }
    public int Count(Func<string, bool> match) { lock (_messages) return _messages.Count(match); }
    public ILogger CreateLogger(string categoryName) => new Logger(this);
    public void Dispose() { }
    private sealed class Logger(CapturedLogs owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) lock (owner._messages) owner._messages.Add(formatter(state, exception));
        }
    }
}

class HarnessGuardException(string message) : Exception(message);

// The same rules as tests/e2e/lib/safety.mjs and activation-tests.cs: only the recorded disposable cluster and tests/output.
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

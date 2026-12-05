#:sdk Microsoft.NET.Sdk.Web
#:project ../../backend/PhotoApp.Api/PhotoApp.Api.csproj
#:property NoWarn=NU1903
#:property PublishAot=false

// Step 9B.4: S3PhotoStorage against the storage contract (IPhotoFileReader / IPhotoFileWriter / IPhotoFileDeleter).
// NO database. NO AWS account.
//   Part 1  The contract with an in-memory fake S3 client (no network at all). The fake can refuse, fail, lose an
//           answer after storing, conflict or wait for cancellation on purpose, so every error path is reachable:
//           collisions, lost answers, retries that collide with our own object, 409 conflicts, denied, missing bucket,
//           outage, network failure, timeout, cancellation, stream ownership and response disposal.
//   Part 2  The same contract against the DISPOSABLE S3-compatible test service (photoapp-regression-s3 on
//           127.0.0.1:5436, bucket photoapp-regression-test, synthetic credentials of this run). Real conditional
//           create, real concurrent writes, real error codes, large objects. Skipped with --contract-only.
// AWS isolation as in s3-config-tests.cs. Started by tests/scripts/run-tests.sh (suite "s3-harness").
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging.Abstractions;
using PhotoApp.Api.Photos;

var contractOnly = args.Contains("--contract-only");
string work;
S3TestTarget? target = null;
try
{
    work = Guard.VerifyWork();
    AwsIsolation.Apply(work);
    if (!contractOnly) target = Guard.VerifyS3Target();
}
catch (HarnessGuardException error)
{
    Console.WriteLine($"REFUSED: {error.Message}");
    return 2;
}

int pass = 0, fail = 0;
void Check(string name, bool ok, string detail = "") { if (ok) pass++; else fail++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(!ok && detail != "" ? "  -> " + detail : "")}"); }
async Task<Exception?> Catch(Func<Task> action) { try { await action(); return null; } catch (Exception exception) { return exception; } }
static async Task<byte[]> ReadAll(Stream s) { var m = new MemoryStream(); await s.CopyToAsync(m); return m.ToArray(); }

const string SecretLike = "Secret-Like-Value-7f3a91";
var logs = new CapturedLogs();
var loggerFactory = LoggerFactory.Create(l => l.AddProvider(logs));
bool Safe(Exception? e) => e is not null && !e.Message.Contains(SecretLike) && !e.Message.Contains("127.0.0.1") && !e.Message.Contains("REQ-") && e.InnerException is null;

// =====================================================================================
Console.WriteLine("== Part 1: the contract with an in-memory fake S3 client (no network)");

var fake = new FakeS3();
var storage = new S3PhotoStorage(fake, "fake-bucket", loggerFactory.CreateLogger<S3PhotoStorage>());
IPhotoFileReader reader = storage; IPhotoFileWriter writer = storage; IPhotoFileDeleter deleter = storage;

// --- save and read
var bytes = RandomNumberGenerator.GetBytes(150_000);
var input = new TrackingStream(new MemoryStream(bytes));
await writer.SaveAsync("p1.png", input, "image/png");
var put = fake.LastPut!;
Check("save: one PUT with If-None-Match: * (atomic create-only), the content type, and this save's id as metadata",
    put.IfNoneMatch == "*" && put.ContentType == "image/png" && fake.Objects["p1.png"].SaveId is { Length: 32 } && fake.Calls.Count(c => c.StartsWith("PUT")) == 1);
Check("save: the caller's stream is not closed and AutoCloseStream / AutoResetStreamPosition are off",
    !input.Disposed && input.CanRead && put.AutoCloseStream == false && put.AutoResetStreamPosition == false);
Check("save: no HEAD before the PUT (collision protection is the PUT condition itself)", !fake.Calls.Any(c => c.StartsWith("HEAD")));
await using (var read = await reader.OpenReadAsync("p1.png"))
{
    Check("read: the exact bytes back, as a forward-only stream (not loaded into a seekable copy)",
        read is S3ObjectReadStream { CanSeek: false } && (await ReadAll(read)).AsSpan().SequenceEqual(bytes));
}
Check("read: disposing the returned stream disposed the S3 response stream exactly once", fake.ResponseStreams.Single().Disposals == 1, $"{fake.ResponseStreams.Single().Disposals}");
var twice = await reader.OpenReadAsync("p1.png");
twice!.Dispose(); twice.Dispose();
Check("read: disposing twice is harmless (still one disposal of the response)", fake.ResponseStreams.Last().Disposals == 1);
var partial = await reader.OpenReadAsync("p1.png");
var buffer = new byte[100];
_ = await partial!.ReadAsync(buffer);
await partial.DisposeAsync();
Check("read: a partly read stream that is disposed releases its response too", fake.ResponseStreams.Last().Disposals == 1 && buffer.AsSpan().SequenceEqual(bytes.AsSpan(0, 100)));
var positioned = new MemoryStream(bytes) { Position = 1000 };
await writer.SaveAsync("p-pos.bin", positioned, "application/octet-stream");
Check("save: reads the content from its current position to the end", fake.Objects["p-pos.bin"].Bytes.AsSpan().SequenceEqual(bytes.AsSpan(1000)));
Check("read: a missing object returns null", await reader.OpenReadAsync("missing.png") is null);

// --- delete
fake.Objects["keep.png"] = ([7], "image/png", "other");
await deleter.DeleteAsync("p-pos.bin");
Check("delete: removes only the requested key (the other objects are still there)", !fake.Objects.ContainsKey("p-pos.bin") && fake.Objects.ContainsKey("keep.png") && fake.Objects.ContainsKey("p1.png"));
Check("delete: a missing key is not an error (idempotent)", await Catch(() => deleter.DeleteAsync("p-pos.bin")) is null);
fake.Fault = (op, _) => op == "DELETE" ? S3Error(HttpStatusCode.NotFound, "NoSuchKey") : null;
Check("delete: a service that answers 'NoSuchKey' is not an error either", await Catch(() => deleter.DeleteAsync("gone.png")) is null);
fake.Fault = null;

// --- invalid keys: refused before any request
var callsBefore = fake.Calls.Count;
foreach (var bad in new[] { "", "../x.png", "a/b.png", "a\\b.png", "CON.png", "x.png.", ".hidden", "with space.png", new string('a', 201) })
{
    Check($"invalid key '{(bad.Length > 20 ? bad[..20] + "..." : bad)}': read, save and delete throw InvalidPhotoKeyException",
        await Catch(() => reader.OpenReadAsync(bad)) is InvalidPhotoKeyException && await Catch(() => writer.SaveAsync(bad, new MemoryStream([1]), "image/png")) is InvalidPhotoKeyException
        && await Catch(() => deleter.DeleteAsync(bad)) is InvalidPhotoKeyException);
}
Check("invalid keys: no request reached S3", fake.Calls.Count == callsBefore);

// --- collision with an existing object
fake.Objects["taken.png"] = ([1, 2, 3], "image/png", "someone-else");
fake.Calls.Clear();
var collision = await Catch(() => writer.SaveAsync("taken.png", new MemoryStream([9, 9]), "image/png"));
Check("existing key: PhotoFileAlreadyExistsException", collision is PhotoFileAlreadyExistsException, collision?.GetType().Name ?? "no error");
Check("... the existing object is unchanged and was NOT deleted (no compensation on a pre-existing object)",
    fake.Objects["taken.png"].Bytes.SequenceEqual(new byte[] { 1, 2, 3 }) && !fake.Calls.Any(c => c.StartsWith("DELETE")));

// --- concurrent saves of the same key
var contents = Enumerable.Range(0, 20).Select(i => RandomNumberGenerator.GetBytes(5000 + i)).ToArray();
var results = await Task.WhenAll(contents.Select(c => Task.Run(() => Catch(() => writer.SaveAsync("race.png", new MemoryStream(c), "image/png")))));
var winners = results.Select((e, i) => (e, i)).Where(r => r.e is null).ToList();
Check("20 concurrent saves of one key: exactly one succeeds, 19 get PhotoFileAlreadyExistsException",
    winners.Count == 1 && results.Count(e => e is PhotoFileAlreadyExistsException) == 19, string.Join(",", results.Select(e => e?.GetType().Name ?? "ok").Distinct()));
Check("... the stored object is exactly the winner's content", winners.Count == 1 && fake.Objects["race.png"].Bytes.AsSpan().SequenceEqual(contents[winners[0].i]));

// --- uncertain outcomes
fake.Calls.Clear();
fake.FaultAfterPut = (_, key) => key == "lost-retry.png" ? S3Error(HttpStatusCode.PreconditionFailed, "PreconditionFailed") : null;
var lostRetry = await Catch(() => writer.SaveAsync("lost-retry.png", new MemoryStream(bytes), "image/png"));
Check("answer lost, the SDK's retry then gets 412 because of OUR object: the save id proves it, the save succeeds",
    lostRetry is null && fake.Objects["lost-retry.png"].Bytes.AsSpan().SequenceEqual(bytes) && !fake.Calls.Any(c => c.StartsWith("DELETE")), lostRetry?.Message ?? "");

fake.Calls.Clear();
fake.FaultAfterPut = (_, key) => key == "lost-network.png" ? new HttpRequestException($"connection reset by 127.0.0.1:5436 {SecretLike}") : null;
var lostNetwork = await Catch(() => writer.SaveAsync("lost-network.png", new MemoryStream(bytes), "image/png"));
Check("stored but the answer was lost (network error): PhotoStorageException 'could not be reached'",
    lostNetwork is PhotoStorageException { Message: var ln } && ln.Contains("could not be reached") && lostNetwork is not PhotoFileAlreadyExistsException, lostNetwork?.Message ?? "no error");
Check("... the object proven to be this save's was removed (the caller can treat the key as not created)",
    !fake.Objects.ContainsKey("lost-network.png") && fake.Calls.Count(c => c == "HEAD lost-network.png") == 1 && fake.Calls.Count(c => c == "DELETE lost-network.png") == 1);
Check("... the clean-up used no cancellable token (it must also run for a cancelled request)", fake.TokenCancellableFor("HEAD lost-network.png") == false && fake.TokenCancellableFor("DELETE lost-network.png") == false);
Check("... the message is safe: no raw SDK text, no address, no inner exception", Safe(lostNetwork), lostNetwork?.Message ?? "");

fake.Calls.Clear();
fake.FaultAfterPut = (_, key) => key == "lost-503.png" ? S3Error(HttpStatusCode.ServiceUnavailable, "ServiceUnavailable") : null;
var lost503 = await Catch(() => writer.SaveAsync("lost-503.png", new MemoryStream(bytes), "image/png"));
Check("stored but answered 503: PhotoStorageException 'unavailable (ServiceUnavailable, HTTP 503)' and our object removed",
    lost503 is PhotoStorageException { Message: var l5 } && l5.Contains("the service is unavailable (ServiceUnavailable, HTTP 503)") && !fake.Objects.ContainsKey("lost-503.png"), lost503?.Message ?? "");

fake.Objects["not-mine.png"] = ([5, 5], "image/png", "another-save");
fake.Calls.Clear();
fake.Fault = (op, key) => op == "PUT" && key == "not-mine.png" ? new TaskCanceledException("simulated timeout") : null;
var notMine = await Catch(() => writer.SaveAsync("not-mine.png", new MemoryStream(bytes), "image/png"));
Check("unclear failure while ANOTHER save's object has the key: that object is never deleted",
    notMine is PhotoStorageException && fake.Objects["not-mine.png"].Bytes.SequenceEqual(new byte[] { 5, 5 }) && !fake.Calls.Any(c => c.StartsWith("DELETE")));
Check("... a timeout (not the caller's cancellation) is a PhotoStorageException 'did not answer in time', not OperationCanceledException",
    notMine is PhotoStorageException { Message: var nm } && nm.Contains("did not answer in time"), notMine?.Message ?? "");

logs.Clear();
fake.Calls.Clear();
fake.Fault = (op, key) => key == "unknown.png" && op is "PUT" or "HEAD" ? new HttpRequestException("down") : null;
var unknown = await Catch(() => writer.SaveAsync("unknown.png", new MemoryStream(bytes), "image/png"));
Check("unclear failure and the check fails too: PhotoStorageException, nothing deleted, a warning that an object may be left",
    unknown is PhotoStorageException && !fake.Calls.Any(c => c.StartsWith("DELETE")) && logs.Any(m => m.Contains("may be left in storage") && m.Contains("unknown.png")));

logs.Clear();
fake.Fault = (op, key) => key == "undeletable.png" && op == "DELETE" ? S3Error(HttpStatusCode.Forbidden, "AccessDenied") : null;
fake.FaultAfterPut = (_, key) => key == "undeletable.png" ? new HttpRequestException("reset") : null;
var undeletable = await Catch(() => writer.SaveAsync("undeletable.png", new MemoryStream(bytes), "image/png"));
Check("our object cannot be removed after an unclear failure: PhotoStorageException and a warning naming the leftover",
    undeletable is PhotoStorageException && logs.Any(m => m.Contains("could not be removed and was left in storage") && m.Contains("undeletable.png") && m.Contains("AccessDenied, HTTP 403")));
Check("... no log line contains raw SDK text or an address", !logs.Any(m => m.Contains(SecretLike) || m.Contains("127.0.0.1")));
fake.Fault = null; fake.FaultAfterPut = null;

// --- 409 ConditionalRequestConflict and other 409 / 412 codes
fake.Calls.Clear();
fake.Fault = (op, key) => op == "PUT" && key == "conflict-empty.png" ? S3Error(HttpStatusCode.Conflict, "ConditionalRequestConflict") : null;
var conflictEmpty = await Catch(() => writer.SaveAsync("conflict-empty.png", new MemoryStream([1]), "image/png"));
Check("409 ConditionalRequestConflict and no object afterwards: PhotoStorageException 'conflicting write ... Nothing was stored', NOT a collision",
    conflictEmpty is PhotoStorageException { Message: var ce } && ce.Contains("conflicting write") && ce.Contains("Nothing was stored") && conflictEmpty is not PhotoFileAlreadyExistsException, conflictEmpty?.Message ?? "");
fake.Objects["conflict-other.png"] = ([4], "image/png", "winner");
fake.Fault = (op, key) => op == "PUT" && key == "conflict-other.png" ? S3Error(HttpStatusCode.Conflict, "ConditionalRequestConflict") : null;
Check("409 ConditionalRequestConflict while another save's object now exists: PhotoFileAlreadyExistsException, the object kept",
    await Catch(() => writer.SaveAsync("conflict-other.png", new MemoryStream([1]), "image/png")) is PhotoFileAlreadyExistsException && fake.Objects["conflict-other.png"].Bytes.SequenceEqual(new byte[] { 4 }));
fake.Calls.Clear();
fake.Fault = (op, key) => op == "PUT" && key == "busy.png" ? S3Error(HttpStatusCode.Conflict, "OperationAborted") : null;
var otherConflict = await Catch(() => writer.SaveAsync("busy.png", new MemoryStream([1]), "image/png"));
Check("409 with another code (OperationAborted): an ordinary PhotoStorageException 'refused (OperationAborted, HTTP 409)', not a collision; ownership checked, nothing deleted",
    otherConflict is PhotoStorageException { Message: var oc } && oc.Contains("the request was refused (OperationAborted, HTTP 409)") && otherConflict is not PhotoFileAlreadyExistsException
    && fake.Calls.Count(c => c == "HEAD busy.png") == 1 && !fake.Calls.Any(c => c.StartsWith("DELETE")), otherConflict?.Message ?? "");
fake.Fault = null;

// --- denied, missing bucket, outage, network: never "missing", never a collision
foreach (var (label, error, expected) in new (string, Func<Exception>, string)[]
{
    ("access denied (403)", () => S3Error(HttpStatusCode.Forbidden, "AccessDenied"), "access was denied (check the S3 credentials and permissions) (AccessDenied, HTTP 403)"),
    ("missing bucket (404 NoSuchBucket)", () => S3Error(HttpStatusCode.NotFound, "NoSuchBucket"), "the bucket does not exist (NoSuchBucket, HTTP 404)"),
    ("service outage (503)", () => S3Error(HttpStatusCode.ServiceUnavailable, "SlowDown"), "the service is unavailable (SlowDown, HTTP 503)"),
    ("internal error (500)", () => S3Error(HttpStatusCode.InternalServerError, "InternalError"), "the service is unavailable (InternalError, HTTP 500)"),
    ("throttled (429)", () => S3Error(HttpStatusCode.TooManyRequests, "TooManyRequests"), "the service is busy or did not answer in time"),
    ("network failure", () => new HttpRequestException($"No connection could be made 127.0.0.1:5436 {SecretLike}"), "the service could not be reached (network error)"),
    ("socket failure", () => new SocketException((int)SocketError.ConnectionRefused), "the service could not be reached (network error)"),
    ("SDK client error", () => new AmazonClientException($"client failure {SecretLike}"), "the service could not be reached (network error)"),
    ("timeout", () => new TaskCanceledException("timeout"), "the service did not answer in time (timeout)"),
})
{
    fake.Fault = (_, _) => error();
    var readError = await Catch(() => reader.OpenReadAsync("p1.png"));
    var saveError = await Catch(() => writer.SaveAsync("new-key.png", new MemoryStream([1]), "image/png"));
    var deleteError = await Catch(() => deleter.DeleteAsync("p1.png"));
    Check($"{label}: read throws PhotoStorageException (NOT null: not mistaken for a missing photo)",
        readError is PhotoStorageException { Message: var rm } && rm.Contains(expected) && readError is not PhotoFileAlreadyExistsException, readError?.Message ?? "returned without error");
    Check($"{label}: save and delete throw PhotoStorageException with the same reason",
        saveError is PhotoStorageException { Message: var sm } && sm.Contains(expected) && saveError is not PhotoFileAlreadyExistsException && deleteError is PhotoStorageException { Message: var dm } && dm.Contains(expected),
        $"{saveError?.Message} | {deleteError?.Message}");
    Check($"{label}: messages are safe (no raw SDK text, address or request id; no inner exception)", Safe(readError) && Safe(saveError) && Safe(deleteError), readError?.Message ?? "");
}
fake.Fault = null;
fake.Calls.Clear();
fake.Fault = (op, key) => op == "PUT" && key == "denied.png" ? S3Error(HttpStatusCode.Forbidden, "AccessDenied") : null;
await Catch(() => writer.SaveAsync("denied.png", new MemoryStream([1]), "image/png"));
Check("403 for a save that stored nothing: a final 4xx proves nothing about earlier attempts, so ownership is checked (one HEAD); nothing is deleted",
    fake.Calls.Count(c => c == "HEAD denied.png") == 1 && !fake.Calls.Any(c => c.StartsWith("DELETE")));
fake.Fault = null;

// --- correction 3: an earlier attempt may have succeeded although the final answer is an error
async Task<(Exception? Error, List<string> Calls)> SaveWith(string key, Func<string, string, Exception?>? before, Func<string, string, Exception?>? after)
{
    fake.Calls.Clear(); logs.Clear();
    fake.Fault = before; fake.FaultAfterPut = after;
    var error = await Catch(() => writer.SaveAsync(key, new MemoryStream(bytes), "image/png"));
    fake.Fault = null; fake.FaultAfterPut = null;
    lock (fake.Calls) return (error, fake.Calls.ToList());
}
var (late403, late403Calls) = await SaveWith("late-403.png", null, (_, _) => S3Error(HttpStatusCode.Forbidden, "AccessDenied"));
Check("earlier attempt stored the object, final answer 403: the original failure is reported ('access was denied (AccessDenied, HTTP 403)')",
    late403 is PhotoStorageException { Message: var l4 } && l4.Contains("access was denied") && l4.Contains("AccessDenied, HTTP 403"), late403?.Message ?? "no error");
Check("... the object proven to be this save's was removed (HEAD, then DELETE)",
    !fake.Objects.ContainsKey("late-403.png") && late403Calls.SequenceEqual(new[] { "PUT late-403.png", "HEAD late-403.png", "DELETE late-403.png" }), string.Join(",", late403Calls));
foreach (var (code, status) in new[] { ("InvalidRequest", HttpStatusCode.BadRequest), ("OperationAborted", HttpStatusCode.Conflict), ("NoSuchBucket", HttpStatusCode.NotFound) })
{
    var (late, lateCalls) = await SaveWith($"late-{code.ToLowerInvariant()}.png", null, (_, _) => S3Error(status, code));
    Check($"earlier attempt stored the object, final answer {(int)status} {code}: PhotoStorageException with that code, not a collision, and our object removed",
        late is PhotoStorageException { Message: var lm } && lm.Contains($"{code}, HTTP {(int)status}") && late is not PhotoFileAlreadyExistsException
        && !fake.Objects.ContainsKey($"late-{code.ToLowerInvariant()}.png") && lateCalls.Count(c => c.StartsWith("DELETE")) == 1, late?.Message ?? "no error");
}
fake.Objects["mismatch.png"] = ([6, 6], "image/png", "another-save");
var (mismatch, mismatchCalls) = await SaveWith("mismatch.png", (op, _) => op == "PUT" ? S3Error(HttpStatusCode.Forbidden, "AccessDenied") : null, null);
Check("final 403 while ANOTHER save's object has the key (ownership mismatch): nothing deleted, that object unchanged, original failure reported",
    mismatch is PhotoStorageException { Message: var mm } && mm.Contains("access was denied") && !mismatchCalls.Any(c => c.StartsWith("DELETE")) && fake.Objects["mismatch.png"].Bytes.SequenceEqual(new byte[] { 6, 6 }));
var (unverified, unverifiedCalls) = await SaveWith("unverified.png", (op, _) => op == "HEAD" ? new HttpRequestException("down") : null, (_, _) => S3Error(HttpStatusCode.Forbidden, "AccessDenied"));
Check("final 403 and the ownership check fails: nothing deleted (unknown ownership), the original 403 is reported, a warning names the possible leftover",
    unverified is PhotoStorageException { Message: var um } && um.Contains("access was denied") && !unverifiedCalls.Any(c => c.StartsWith("DELETE")) && fake.Objects.ContainsKey("unverified.png")
    && logs.Any(m => m.Contains("could not be checked") && m.Contains("unverified.png")));
var (unexpectedHead, unexpectedHeadCalls) = await SaveWith("head-throws.png", (op, _) => op == "HEAD" ? new InvalidOperationException($"unexpected {SecretLike}") : null, (_, _) => new HttpRequestException("reset"));
Check("the ownership check throws an unexpected exception: it does not replace the original failure, nothing is deleted",
    unexpectedHead is PhotoStorageException { Message: var uh } && uh.Contains("could not be reached") && !unexpectedHeadCalls.Any(c => c.StartsWith("DELETE")) && !logs.Any(m => m.Contains(SecretLike)));
var (cleanupFails, _) = await SaveWith("cleanup-fails.png", (op, _) => op == "DELETE" ? S3Error(HttpStatusCode.InternalServerError, "InternalError") : null, (_, _) => S3Error(HttpStatusCode.Forbidden, "AccessDenied"));
Check("final 403 and the clean-up DELETE fails: the original 403 is reported (not the 500), and a warning names the leftover",
    cleanupFails is PhotoStorageException { Message: var cf } && cf.Contains("AccessDenied, HTTP 403") && !cf.Contains("InternalError")
    && logs.Any(m => m.Contains("could not be removed and was left in storage") && m.Contains("cleanup-fails.png") && m.Contains("InternalError, HTTP 500")));
var (cleanupThrows, _) = await SaveWith("cleanup-throws.png", (op, _) => op == "DELETE" ? new InvalidOperationException($"unexpected {SecretLike}") : null, (_, _) => new HttpRequestException("reset"));
Check("the clean-up DELETE throws an unexpected exception: the original failure is still reported, the warning says 'unexpected error' without its text",
    cleanupThrows is PhotoStorageException { Message: var ct } && ct.Contains("could not be reached") && logs.Any(m => m.Contains("cleanup-throws.png") && m.Contains("unexpected error")) && !logs.Any(m => m.Contains(SecretLike)));
fake.Calls.Clear();
fake.DelayedPutKey = "delayed.png";
var delayed = await Catch(() => writer.SaveAsync("delayed.png", new MemoryStream(bytes), "image/png"));
var delayedCalls = fake.Calls.ToList();
Check("delayed PUT: the call times out before the object exists; the check finds nothing, so nothing is deleted",
    delayed is PhotoStorageException { Message: var dl } && dl.Contains("did not answer in time") && delayedCalls.Contains("HEAD delayed.png") && !delayedCalls.Any(c => c.StartsWith("DELETE")));
fake.CompleteDelayedPut();
Check("... the delayed attempt completes afterwards: its object stays as an orphan (documented limitation; never a wrong deletion)",
    fake.Objects.TryGetValue("delayed.png", out var orphan) && orphan.Bytes.AsSpan().SequenceEqual(bytes));
fake.DelayedPutKey = null;

// --- cancellation
fake.Calls.Clear();
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    Check("already cancelled: read, save and delete throw OperationCanceledException and send nothing",
        await Catch(() => reader.OpenReadAsync("p1.png", cancelled.Token)) is OperationCanceledException && await Catch(() => writer.SaveAsync("c.png", new MemoryStream([1]), "image/png", cancelled.Token)) is OperationCanceledException
        && await Catch(() => deleter.DeleteAsync("p1.png", cancelled.Token)) is OperationCanceledException && fake.Calls.Count == 0);
}
using (var cts = new CancellationTokenSource())
{
    fake.StoreThenWaitForCancellation = "cancel-mid.png";
    var save = writer.SaveAsync("cancel-mid.png", new MemoryStream(bytes), "image/png", cts.Token);
    await fake.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(20));
    cts.Cancel();
    var cancelError = await Catch(() => save);
    Check("cancelled while the PUT was in progress (after S3 stored it): OperationCanceledException, not PhotoStorageException",
        cancelError is OperationCanceledException, cancelError?.GetType().Name ?? "no error");
    Check("... the object this save stored was removed with an uncancellable clean-up", !fake.Objects.ContainsKey("cancel-mid.png") && fake.TokenCancellableFor("DELETE cancel-mid.png") == false);
    fake.StoreThenWaitForCancellation = null;
}
using (var cts = new CancellationTokenSource())
{
    fake.Fault = (op, _) => { if (op is "GET" or "DELETE") { cts.Cancel(); cts.Token.ThrowIfCancellationRequested(); } return null; };
    Check("cancelled during a read: OperationCanceledException (not PhotoStorageException, not null)", await Catch(() => reader.OpenReadAsync("p1.png", cts.Token)) is OperationCanceledException);
}
using (var cts = new CancellationTokenSource())
{
    fake.Fault = (op, _) => { if (op == "DELETE") { cts.Cancel(); cts.Token.ThrowIfCancellationRequested(); } return null; };
    Check("cancelled during a delete: OperationCanceledException", await Catch(() => deleter.DeleteAsync("p1.png", cts.Token)) is OperationCanceledException);
}
using (var cts = new CancellationTokenSource())
{
    fake.Fault = (op, _) => { if (op == "GET") { cts.Cancel(); return new IOException("connection aborted"); } return null; };
    Check("cancelled, and the SDK reports it as an I/O error: still OperationCanceledException (the caller's cancellation wins)",
        await Catch(() => reader.OpenReadAsync("p1.png", cts.Token)) is OperationCanceledException);
}
fake.Fault = null;

using (var cts = new CancellationTokenSource())
{
    logs.Clear();
    fake.StoreThenWaitForCancellation = "cancel-check-fails.png";
    fake.Waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    fake.Fault = (op, _) => op == "HEAD" ? new InvalidOperationException("check failed") : null;
    var save = writer.SaveAsync("cancel-check-fails.png", new MemoryStream(bytes), "image/png", cts.Token);
    await fake.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(20));
    cts.Cancel();
    var cancelError = await Catch(() => save);
    Check("cancelled during the PUT and the ownership check then fails: the ORIGINAL cancellation is reported (same token), nothing deleted, a warning logged",
        cancelError is OperationCanceledException oce && oce.CancellationToken == cts.Token && fake.Objects.ContainsKey("cancel-check-fails.png")
        && logs.Any(m => m.Contains("could not be checked") && m.Contains("cancel-check-fails.png")), cancelError?.GetType().Name ?? "no error");
    fake.StoreThenWaitForCancellation = null;
    fake.Fault = null;
}

// --- response disposal: asynchronous disposal and read failures
var asyncRead = await reader.OpenReadAsync("p1.png");
await asyncRead!.DisposeAsync();
await asyncRead.DisposeAsync();
Check("read: DisposeAsync (twice) releases the response stream exactly once", fake.ResponseStreams.Last().Disposals == 1, $"{fake.ResponseStreams.Last().Disposals}");
fake.FailingReadKey = "p1.png";
var failing = await reader.OpenReadAsync("p1.png");
var readFailure = await Catch(async () => { _ = await failing!.ReadAsync(new byte[10]); });
failing!.Dispose();
Check("read: a read that fails surfaces as IOException, and disposing afterwards still releases the response exactly once",
    readFailure is IOException && fake.ResponseStreams.Last().Disposals == 1, $"{readFailure?.GetType().Name} {fake.ResponseStreams.Last().Disposals}");
fake.FailingReadKey = null;

// --- ownership and disposal
storage.Dispose(); storage.Dispose(); storage.Dispose();
Check("Dispose three times: the client was disposed exactly once", fake.Disposals == 1, $"{fake.Disposals}");
Check("after Dispose: ObjectDisposedException, no request", await Catch(() => reader.OpenReadAsync("p1.png")) is ObjectDisposedException);
Check("Part 1: nothing in the log contains raw SDK text or an address", !logs.Any(m => m.Contains(SecretLike) || m.Contains("127.0.0.1")));

// =====================================================================================
if (target is null)
{
    Console.WriteLine("\n== Part 2 not run (--contract-only): no S3-compatible service was used");
    Console.WriteLine($"\n{pass} passed, {fail} failed");
    return fail == 0 ? 0 : 1;
}
Console.WriteLine("\n== Part 2: the disposable S3-compatible test service (127.0.0.1:5436, bucket photoapp-regression-test)");

S3StorageCreator.Settings Settings(string bucket, string secret, string endpoint) =>
    new(bucket, "us-east-1", new Uri(endpoint), true, target.AccessKey, secret);
var testSettings = Settings(target.Bucket, target.SecretKey, target.Endpoint);
using var raw = S3StorageCreator.CreateClient(testSettings);   // the same client construction as the application

// Identity: the resolved endpoint of the real client, and the marker object this run's setup wrote into the bucket.
var resolved = raw.DetermineServiceOperationEndpoint(new GetObjectRequest { BucketName = target.Bucket, Key = "x" }).URL;
Check("the resolved endpoint is exactly the test service, path style, plain HTTP on loopback", resolved.StartsWith("http://127.0.0.1:5436/photoapp-regression-test", StringComparison.Ordinal), resolved);
string marker;
using (var markerResponse = await raw.GetObjectAsync(target.Bucket, S3TestTarget.MarkerKey))
using (var markerReader = new StreamReader(markerResponse.ResponseStream))
{
    marker = (await markerReader.ReadToEndAsync()).Trim();
}
if (marker != target.RunId)
{
    Console.WriteLine("REFUSED: the bucket's marker does not belong to this test run");
    return 2;
}
Check("the bucket holds this run's marker (the test service and bucket of THIS run)", true);

var live = (S3PhotoStorage)new S3StorageCreator(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
{
    ["Storage:S3:BucketName"] = target.Bucket, ["Storage:S3:Region"] = "us-east-1", ["Storage:S3:ServiceUrl"] = target.Endpoint,
    ["Storage:S3:ForcePathStyle"] = "true", ["Storage:S3:AccessKeyId"] = target.AccessKey, ["Storage:S3:SecretAccessKey"] = target.SecretKey,
}).Build(), loggerFactory).CreateConfiguredStorage();
var prefix = "s3h-" + Guid.NewGuid().ToString("N")[..8] + "-";   // every key this part writes starts with it
var written = new List<string>();
string K(string name) { var key = prefix + name; written.Add(key); return key; }

// --- save, read, delete
var small = RandomNumberGenerator.GetBytes(200_000);
var k1 = K("small.png");
var callerStream = new TrackingStream(new MemoryStream(small));
await live.SaveAsync(k1, callerStream, "image/png");
Check("save + read: byte-identical", await live.OpenReadAsync(k1) is { } r1 && (await ReadAll(r1)).AsSpan().SequenceEqual(small) && await DisposeAndTrue(r1));
Check("save: the caller's stream was not closed", !callerStream.Disposed && callerStream.CanRead);
var head = await raw.GetObjectMetadataAsync(target.Bucket, k1);
Check("the object has the content type and a save id; it is a flat key (no folders)",
    head.Headers.ContentType == "image/png" && head.Metadata[S3PhotoStorage.SaveIdMetadataKey] is { Length: 32 } && !k1.Contains('/'));
var largePath = Path.Combine(work, "large.bin");
await File.WriteAllBytesAsync(largePath, RandomNumberGenerator.GetBytes(25_000_000));
var k2 = K("large.jpg");
await using (var largeFile = new FileStream(largePath, FileMode.Open, FileAccess.Read)) { await live.SaveAsync(k2, largeFile, "image/jpeg"); }
await using (var largeRead = await live.OpenReadAsync(k2))
await using (var largeFile = new FileStream(largePath, FileMode.Open, FileAccess.Read))
{
    Check("a 25 MB object (the largest package limit is 30 MB) is saved with one PUT and streamed back byte-identically",
        largeRead is S3ObjectReadStream && SHA256.HashData(await ReadAll(largeRead)).SequenceEqual(SHA256.HashData(largeFile)));
}
var kPos = K("pos.bin");
await live.SaveAsync(kPos, new MemoryStream(small) { Position = 1234 }, "application/octet-stream");
Check("save reads from the stream's current position", await live.OpenReadAsync(kPos) is { } rp && (await ReadAll(rp)).AsSpan().SequenceEqual(small.AsSpan(1234)) && await DisposeAndTrue(rp));
Check("read of a missing key returns null", await live.OpenReadAsync(prefix + "missing.png") is null);
await live.DeleteAsync(kPos);
Check("delete removes the object; a second delete of the same key is no error",
    await live.OpenReadAsync(kPos) is null && await Catch(() => live.DeleteAsync(kPos)) is null);
Check("delete of a key that never existed is no error", await Catch(() => live.DeleteAsync(prefix + "never.png")) is null);
Check("the other objects are untouched by deletes", await live.OpenReadAsync(k1) is { } stillThere && await DisposeAndTrue(stillThere));

// --- real conditional create
var collisionOnServer = await Catch(() => live.SaveAsync(k1, new MemoryStream([1, 2, 3]), "image/png"));
Check("REAL conditional create: a second save of an existing key -> PhotoFileAlreadyExistsException", collisionOnServer is PhotoFileAlreadyExistsException, collisionOnServer?.Message ?? "no error (the service ignored If-None-Match!)");
Check("... the existing object is unchanged", await live.OpenReadAsync(k1) is { } r1b && (await ReadAll(r1b)).AsSpan().SequenceEqual(small) && await DisposeAndTrue(r1b));
var raceKey = K("race.png");
var raceContents = Enumerable.Range(0, 10).Select(i => RandomNumberGenerator.GetBytes(300_000 + i)).ToArray();
var raceResults = await Task.WhenAll(raceContents.Select(c => Task.Run(() => Catch(() => live.SaveAsync(raceKey, new MemoryStream(c), "image/png")))));
var raceWinners = raceResults.Select((e, i) => (e, i)).Where(r => r.e is null).ToList();
Check("REAL concurrency: 10 simultaneous saves of one key -> exactly one succeeds",
    raceWinners.Count == 1, string.Join(",", raceResults.Select(e => e?.GetType().Name ?? "ok")));
Check("... every other save failed with a PhotoStorageException (a collision, or a conflict that stored nothing)",
    raceResults.Count(e => e is PhotoStorageException) == 9, string.Join(" | ", raceResults.Where(e => e is not null and not PhotoFileAlreadyExistsException).Select(e => e!.Message).Distinct()));
Check("... the stored object is exactly the winner's content",
    raceWinners.Count == 1 && await live.OpenReadAsync(raceKey) is { } rr && (await ReadAll(rr)).AsSpan().SequenceEqual(raceContents[raceWinners[0].i]) && await DisposeAndTrue(rr));

// --- invalid keys and cancellation
Check("invalid keys are refused before any request", await Catch(() => live.SaveAsync("../escape.png", new MemoryStream([1]), "image/png")) is InvalidPhotoKeyException
    && await Catch(() => live.OpenReadAsync("a/b.png")) is InvalidPhotoKeyException && await Catch(() => live.DeleteAsync("")) is InvalidPhotoKeyException);
using (var pre = new CancellationTokenSource())
{
    pre.Cancel();
    var kc = K("pre-cancelled.png");
    Check("already cancelled save: OperationCanceledException, nothing stored",
        await Catch(() => live.SaveAsync(kc, new MemoryStream(small), "image/png", pre.Token)) is OperationCanceledException && await live.OpenReadAsync(kc) is null);
}
using (var mid = new CancellationTokenSource())
{
    var km = K("mid-cancelled.png");
    var slow = new SlowStream(RandomNumberGenerator.GetBytes(2_000_000), afterBytes: 200_000, onReached: () => mid.Cancel());
    var midError = await Catch(() => live.SaveAsync(km, slow, "image/png", mid.Token));
    Check("save cancelled while the content is being sent: OperationCanceledException", midError is OperationCanceledException, midError?.GetType().Name ?? "no error");
    Check("... no object is left under the key", await live.OpenReadAsync(km) is null);
    Check("... the caller's stream was not closed", !slow.Disposed);
}
using (var readCancel = new CancellationTokenSource())
{
    readCancel.Cancel();
    Check("already cancelled read and delete: OperationCanceledException",
        await Catch(() => live.OpenReadAsync(k1, readCancel.Token)) is OperationCanceledException && await Catch(() => live.DeleteAsync(k1, readCancel.Token)) is OperationCanceledException);
}

// --- response disposal: many reads that are disposed early must not use up connections
var started = DateTime.UtcNow;
for (var i = 0; i < 60; i++)
{
    await using var early = await live.OpenReadAsync(k2);   // 25 MB object, only 1 KB is read
    _ = await early!.ReadAsync(new byte[1024]);
}
Check("60 large reads disposed after 1 KB each: all completed quickly (each response and connection was released)", DateTime.UtcNow - started < TimeSpan.FromSeconds(60), $"{DateTime.UtcNow - started}");

// --- conditional DELETE compatibility probe (exploratory, Step 9B.4; NOT a storage contract requirement).
// Does this server honour If-Match on DeleteObject? Recorded as INFO; only an unexpected outcome is a failure.
{
    var probeKey = K("conditional-delete-probe.bin");
    var probeBytes = RandomNumberGenerator.GetBytes(4096);
    var probeWatch = System.Diagnostics.Stopwatch.StartNew();
    var probePut = await raw.PutObjectAsync(new PutObjectRequest { BucketName = target.Bucket, Key = probeKey, InputStream = new MemoryStream(probeBytes), IfNoneMatch = "*", ContentType = "application/octet-stream" });
    var probeEtag = (await raw.GetObjectMetadataAsync(target.Bucket, probeKey)).ETag;
    Check("conditional DELETE probe: a synthetic object was created and HEAD reports its ETag", !string.IsNullOrEmpty(probeEtag) && probeEtag == probePut.ETag, $"{probePut.ETag} / {probeEtag}");
    var wrongEtag = "\"" + new string('0', 32) + "\"";
    int? wrongStatus = null; string wrongCode = "";
    try
    {
        var wrongDelete = await raw.DeleteObjectAsync(new DeleteObjectRequest { BucketName = target.Bucket, Key = probeKey, IfMatch = wrongEtag });
        wrongStatus = (int)wrongDelete.HttpStatusCode;
    }
    catch (AmazonS3Exception error) { wrongStatus = (int)error.StatusCode; wrongCode = error.ErrorCode ?? ""; }
    byte[]? afterWrong = null;
    try { using var afterResponse = await raw.GetObjectAsync(target.Bucket, probeKey); afterWrong = await ReadAll(afterResponse.ResponseStream); }
    catch (AmazonS3Exception error) when (error.StatusCode == HttpStatusCode.NotFound) { }
    var enforced = wrongStatus == 412 && afterWrong is not null && afterWrong.AsSpan().SequenceEqual(probeBytes);
    var ignored = wrongStatus is >= 200 and < 300 && afterWrong is null;
    Console.WriteLine($"INFO  conditional DELETE with a WRONG If-Match: HTTP {wrongStatus} {wrongCode}; object afterwards: {(afterWrong is null ? "GONE" : afterWrong.AsSpan().SequenceEqual(probeBytes) ? "present, bytes unchanged" : "present, bytes CHANGED")}");
    Check("conditional DELETE probe: the outcome is one of the two known behaviours (412 and object kept, or condition ignored and object deleted)", enforced || ignored, $"HTTP {wrongStatus} {wrongCode}");
    if (enforced)
    {
        var rightDelete = await raw.DeleteObjectAsync(new DeleteObjectRequest { BucketName = target.Bucket, Key = probeKey, IfMatch = probeEtag });
        var gone = false;
        try { await raw.GetObjectMetadataAsync(target.Bucket, probeKey); } catch (AmazonS3Exception error) when (error.StatusCode == HttpStatusCode.NotFound) { gone = true; }
        Console.WriteLine($"INFO  conditional DELETE with the CORRECT If-Match: HTTP {(int)rightDelete.HttpStatusCode}; object afterwards: {(gone ? "GONE" : "still present")}");
        Check("conditional DELETE probe: supported - with the correct ETag the object is deleted", gone);
        Console.WriteLine("INFO  result: this server ENFORCES If-Match on DeleteObject");
    }
    else if (ignored)
    {
        Console.WriteLine("INFO  result: COMPATIBILITY LIMITATION - this server IGNORES If-Match on DeleteObject (deleted despite a wrong ETag)");
    }
    Console.WriteLine($"INFO  conditional DELETE probe took {probeWatch.ElapsedMilliseconds} ms");
}

// --- failures against the real service: never "missing"
async Task FailureChecks(string label, S3StorageCreator.Settings settings, string expected)
{
    using var failing = new S3PhotoStorage(S3StorageCreator.CreateClient(settings), settings.BucketName, loggerFactory.CreateLogger<S3PhotoStorage>());
    var watch = System.Diagnostics.Stopwatch.StartNew();
    var re = await Catch(() => failing.OpenReadAsync(k1));
    var se = await Catch(() => failing.SaveAsync(prefix + "fail.png", new MemoryStream([1]), "image/png"));
    var de = await Catch(() => failing.DeleteAsync(k1));
    Check($"{label}: read throws PhotoStorageException '{expected}' (not null)", re is PhotoStorageException { Message: var m } && m.Contains(expected), re?.Message ?? "returned without error");
    Check($"{label}: save and delete throw PhotoStorageException '{expected}'",
        se is PhotoStorageException { Message: var sm } && sm.Contains(expected) && se is not PhotoFileAlreadyExistsException && de is PhotoStorageException { Message: var dm } && dm.Contains(expected), $"{se?.Message} | {de?.Message}");
    Check($"{label}: messages contain no key id, secret, endpoint or bucket name",
        new[] { re, se, de }.All(e => e is not null && !e.Message.Contains(target.AccessKey) && !e.Message.Contains(target.SecretKey) && !e.Message.Contains("127.0.0.1") && !e.Message.Contains(settings.BucketName)));
    Check($"{label}: bounded - all three finished within 3 minutes (timeout 60 s, at most 2 retries)", watch.Elapsed < TimeSpan.FromMinutes(3), $"{watch.Elapsed}");
}
await FailureChecks("missing bucket", Settings("photoapp-regression-missing", target.SecretKey, target.Endpoint), "the bucket does not exist");
await FailureChecks("wrong secret (permission failure)", Settings(target.Bucket, target.SecretKey + "-wrong", target.Endpoint), "access was denied");
var closedPort = FreeLoopbackPort();
await FailureChecks("nothing listening (outage)", Settings(target.Bucket, target.SecretKey, $"http://127.0.0.1:{closedPort}"), "could not be reached");
Check("the existing object survived every failing request", await live.OpenReadAsync(k1) is { } survivor && (await ReadAll(survivor)).AsSpan().SequenceEqual(small) && await DisposeAndTrue(survivor));

// --- clean-up of this part's own objects (only keys with this run's prefix), then the final state
foreach (var key in written) await live.DeleteAsync(key);
var listed = await raw.ListObjectsV2Async(new ListObjectsV2Request { BucketName = target.Bucket, Prefix = prefix });
Check("clean-up: no object with this part's prefix is left", (listed.S3Objects?.Count ?? 0) == 0, $"{listed.S3Objects?.Count}");
Check("no log line contains the key id, the secret or the endpoint address",
    !logs.Any(m => m.Contains(target.AccessKey) || m.Contains(target.SecretKey) || m.Contains("127.0.0.1")));
live.Dispose(); live.Dispose();

Console.WriteLine($"\n{pass} passed, {fail} failed");
return fail == 0 ? 0 : 1;

static async Task<bool> DisposeAndTrue(Stream s) { await s.DisposeAsync(); return true; }
static int FreeLoopbackPort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }
static AmazonS3Exception S3Error(HttpStatusCode status, string code) => Errors.S3(status, code);

// ---------------------------------------------------------------------------------------------------------------------

// In-memory S3 with the semantics that matter: If-None-Match "*" is an atomic create-only, HEAD returns the metadata,
// GET returns a stream whose disposal is counted. Faults can be injected before an operation or after a stored PUT.
class FakeS3() : AmazonS3Client(new BasicAWSCredentials("FakeKeyId0001", "Fake-Secret-0001"),
    new AmazonS3Config { ServiceURL = "http://127.0.0.1:9", ForcePathStyle = true, AuthenticationRegion = "us-east-1", MaxErrorRetry = 0, IgnoreConfiguredEndpointUrls = true })
{
    public readonly Dictionary<string, (byte[] Bytes, string ContentType, string? SaveId)> Objects = new();
    public readonly List<string> Calls = new();
    public readonly List<TrackingStream> ResponseStreams = new();
    private readonly Dictionary<string, bool> _cancellable = new();
    public Func<string, string, Exception?>? Fault;
    public Func<string, string, Exception?>? FaultAfterPut;
    public string? DelayedPutKey;           // the PUT times out first and is stored only when CompleteDelayedPut is called
    public string? FailingReadKey;          // GET returns a stream whose reads fail
    private (string Key, byte[] Bytes, string ContentType, string? SaveId)? _delayed;
    public void CompleteDelayedPut() { lock (Objects) { if (_delayed is { } d && !Objects.ContainsKey(d.Key)) Objects[d.Key] = (d.Bytes, d.ContentType, d.SaveId); _delayed = null; } }
    public string? StoreThenWaitForCancellation;
    public TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public PutObjectRequest? LastPut;
    public int Disposals;

    public bool? TokenCancellableFor(string call) { lock (Calls) return _cancellable.TryGetValue(call, out var c) ? c : null; }

    private void Record(string op, string key, CancellationToken token)
    {
        lock (Calls) { Calls.Add($"{op} {key}"); _cancellable[$"{op} {key}"] = token.CanBeCanceled; }
        if (Fault?.Invoke(op, key) is { } error) throw error;
    }

    public override async Task<PutObjectResponse> PutObjectAsync(PutObjectRequest request, CancellationToken cancellationToken = default)
    {
        Record("PUT", request.Key, cancellationToken);
        LastPut = request;
        var copy = new MemoryStream();
        await request.InputStream.CopyToAsync(copy, cancellationToken);
        if (DelayedPutKey == request.Key)
        {
            _delayed = (request.Key, copy.ToArray(), request.ContentType, request.Metadata[S3PhotoStorage.SaveIdMetadataKey]);
            throw new TaskCanceledException("simulated SDK timeout; the request is still on its way");
        }
        lock (Objects)
        {
            if (request.IfNoneMatch == "*" && Objects.ContainsKey(request.Key)) throw Errors.S3(HttpStatusCode.PreconditionFailed, "PreconditionFailed");
            Objects[request.Key] = (copy.ToArray(), request.ContentType, request.Metadata[S3PhotoStorage.SaveIdMetadataKey]);
        }
        if (StoreThenWaitForCancellation == request.Key)
        {
            Waiting.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        if (FaultAfterPut?.Invoke("PUT", request.Key) is { } after) throw after;
        return new PutObjectResponse { HttpStatusCode = HttpStatusCode.OK };
    }

    public override Task<GetObjectResponse> GetObjectAsync(GetObjectRequest request, CancellationToken cancellationToken = default)
    {
        Record("GET", request.Key, cancellationToken);
        lock (Objects)
        {
            if (!Objects.TryGetValue(request.Key, out var stored)) throw Errors.S3(HttpStatusCode.NotFound, "NoSuchKey");
            var stream = new TrackingStream(FailingReadKey == request.Key ? new FailingReadStream() : new MemoryStream(stored.Bytes));
            ResponseStreams.Add(stream);
            return Task.FromResult(new GetObjectResponse { ResponseStream = stream, HttpStatusCode = HttpStatusCode.OK, BucketName = request.BucketName, Key = request.Key });
        }
    }

    public override Task<GetObjectMetadataResponse> GetObjectMetadataAsync(GetObjectMetadataRequest request, CancellationToken cancellationToken = default)
    {
        Record("HEAD", request.Key, cancellationToken);
        lock (Objects)
        {
            // A HEAD answer has no body, so a missing object is a 404 without an error code.
            if (!Objects.TryGetValue(request.Key, out var stored)) throw new AmazonS3Exception("Not Found", ErrorType.Sender, null, "REQ-HEAD", HttpStatusCode.NotFound);
            var response = new GetObjectMetadataResponse { HttpStatusCode = HttpStatusCode.OK };
            if (stored.SaveId is not null) response.Metadata.Add(S3PhotoStorage.SaveIdMetadataKey, stored.SaveId);
            return Task.FromResult(response);
        }
    }

    public override Task<DeleteObjectResponse> DeleteObjectAsync(DeleteObjectRequest request, CancellationToken cancellationToken = default)
    {
        Record("DELETE", request.Key, cancellationToken);
        lock (Objects) Objects.Remove(request.Key);
        return Task.FromResult(new DeleteObjectResponse { HttpStatusCode = HttpStatusCode.NoContent });
    }

    protected override void Dispose(bool disposing) { if (disposing) Interlocked.Increment(ref Disposals); base.Dispose(disposing); }
}

class FailingReadStream : MemoryStream
{
    public override int Read(byte[] buffer, int offset, int count) => throw new IOException("connection reset while reading");
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => throw new IOException("connection reset while reading");
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("connection reset while reading");
}

// Counts disposals; otherwise passes everything to the inner stream.
class TrackingStream(Stream inner) : Stream
{
    public int Disposals;
    public bool Disposed => Disposals > 0;
    public override bool CanRead => !Disposed && inner.CanRead;
    public override bool CanSeek => !Disposed && inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) Disposals++; base.Dispose(disposing); }
}

// A seekable stream that calls onReached once afterBytes have been read, then reads slowly, so a cancellation lands
// while the content is still being sent.
class SlowStream(byte[] data, int afterBytes, Action onReached) : MemoryStream(data)
{
    private bool _reached;
    public bool Disposed;
    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        if (Position >= afterBytes && !_reached) { _reached = true; onReached(); }
        if (_reached) await Task.Delay(50, cancellationToken);
        return await base.ReadAsync(buffer, offset, Math.Min(count, 16_384), cancellationToken);
    }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Position >= afterBytes && !_reached) { _reached = true; onReached(); }
        if (_reached) await Task.Delay(50, cancellationToken);
        return await base.ReadAsync(buffer[..Math.Min(buffer.Length, 16_384)], cancellationToken);
    }
    public override int Read(byte[] buffer, int offset, int count)
    {
        if (Position >= afterBytes && !_reached) { _reached = true; onReached(); }
        if (_reached) Thread.Sleep(50);
        return base.Read(buffer, offset, Math.Min(count, 16_384));
    }
    protected override void Dispose(bool disposing) { if (disposing) Disposed = true; base.Dispose(disposing); }
}

class CapturedLogs : ILoggerProvider
{
    private readonly List<string> _messages = new();
    public void Clear() { lock (_messages) _messages.Clear(); }
    public bool Any(Func<string, bool> match) { lock (_messages) return _messages.Any(match); }
    public ILogger CreateLogger(string categoryName) => new Logger(this);
    public void Dispose() { }
    private sealed class Logger(CapturedLogs owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) lock (owner._messages) owner._messages.Add(formatter(state, exception) + (exception is null ? "" : " | " + exception));
        }
    }
}

class HarnessGuardException(string message) : Exception(message);

static class Errors
{
    // An SDK error whose raw message contains a secret-like value and an address; neither may ever reach a message.
    public static AmazonS3Exception S3(HttpStatusCode status, string code) =>
        new("raw SDK message with Secret-Like-Value-7f3a91 at http://127.0.0.1:5436/fake-bucket", ErrorType.Sender, code, "REQ-12345", status);
}

record S3TestTarget(string Endpoint, string Bucket, string AccessKey, string SecretKey, string RunId)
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
        if (File.Exists(Path.Combine(work, "no-aws-config")) || File.Exists(Path.Combine(work, "no-aws-credentials")))
        {
            throw new HarnessGuardException("the isolated AWS config paths must not exist");
        }
        Amazon.AWSConfigs.AWSProfilesLocation = Path.Combine(work, "no-aws-credentials");
    }
}

static class Guard
{
    static string Need(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : throw new HarnessGuardException($"{name} is missing");

    static void Require(bool ok, string reason) { if (!ok) throw new HarnessGuardException(reason); }

    // A new, empty folder inside tests/output with no link or junction on the way.
    public static string VerifyWork()
    {
        var outputDir = Path.GetFullPath(Need("TEST_OUTPUT_DIR")).TrimEnd(Path.DirectorySeparatorChar);
        Require(Path.GetFileName(outputDir) == "output" && Path.GetFileName(Path.GetDirectoryName(outputDir)) == "tests", "TEST_OUTPUT_DIR must be the tests/output folder");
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
        return work;
    }

    // Only the disposable test service of the active run: exact loopback endpoint, exact bucket, synthetic credentials
    // generated for this run. A real AWS endpoint, bucket or key can never pass. (test-env.sh has already compared the
    // full container id with the run record; the marker object is checked once the client exists.)
    public static S3TestTarget VerifyS3Target()
    {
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
        return new S3TestTarget(endpoint, bucket, accessKey, secretKey, runId);
    }
}

using System.Net;
using System.Net.Sockets;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace PhotoApp.Api.Photos;

// Photo storage in one S3 bucket (Amazon S3 or an S3-compatible service). Created by S3StorageCreator.
// Follows the same contract as LocalPhotoStorage (see IPhotoFileReader, IPhotoFileWriter and IPhotoFileDeleter),
// so the upload, the downloads, the image endpoints and admin deletion work unchanged.
//
// - Object keys are exactly the existing flat keys (PhotoFileNames), for example "abc.jpg" and "abc_thumb.jpg",
//   so StoredFilePath values in the database stay the same. There are no folders and no public URLs: the bucket
//   stays private and every image still goes through the PhotoApp API.
// - The storage OWNS its S3 client: it gets a client made only for it and releases it in Dispose. The client is
//   reused for every request (one client per application, never one per request).
// - Dispose may be called several times (the four storage registrations share this object); the client is released
//   exactly once.
// - ASSUMPTION: the bucket belongs to this application alone. No other program or person may write to it or delete
//   from it. The clean-up after a failed save relies on this (see RemoveOwnObjectAsync); the bucket is not safe for
//   unrestricted third-party writes.
//
// Errors: a missing object is null (read) or nothing to do (delete). Everything else becomes a PhotoStorageException
// whose message says what kind of problem it was (denied, missing bucket, service unavailable, unreachable, too slow)
// with the S3 error code. The SDK exception is NOT kept as the inner exception, because the error is logged by the
// callers and SDK messages can contain addresses or request details. Cancellation stays OperationCanceledException.
public sealed class S3PhotoStorage : IPhotoStorage, IDisposable
{
    // Every save marks its object with a random id (stored as x-amz-meta-photoapp-save-id). It is used only to answer
    // one question after an unclear result: "is the object under this key the one THIS call wrote?"
    public const string SaveIdMetadataKey = "photoapp-save-id";

    private readonly IAmazonS3 _client;
    private readonly string _bucketName;
    private readonly ILogger<S3PhotoStorage> _logger;
    private int _disposed;

    public S3PhotoStorage(IAmazonS3 client, string bucketName, ILogger<S3PhotoStorage> logger)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _bucketName = string.IsNullOrWhiteSpace(bucketName) ? throw new ArgumentException("A bucket name is required.", nameof(bucketName)) : bucketName;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default)
    {
        PhotoFileNames.EnsureValid(key);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        GetObjectResponse response;

        try
        {
            response = await _client.GetObjectAsync(new GetObjectRequest { BucketName = _bucketName, Key = key }, cancellationToken);
        }
        catch (AmazonS3Exception exception) when (IsMissingObject(exception))
        {
            // Only a confirmed "no such key" is a missing photo. A missing bucket or a denied request is not.
            return null;
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw ToStorageException("read", exception);
        }

        // The object is streamed, not loaded into memory. The returned stream owns the response, so disposing it
        // (File(...) in the controller does that) also releases the HTTP connection.
        return new S3ObjectReadStream(response);
    }

    public async Task SaveAsync(string key, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        PhotoFileNames.EnsureValid(key);
        ArgumentNullException.ThrowIfNull(content);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        var saveId = Guid.NewGuid().ToString("N");
        var request = new PutObjectRequest
        {
            BucketName = _bucketName,
            Key = key,
            InputStream = content,
            ContentType = contentType,
            // Atomic "create only": S3 itself refuses the write if any object already has this key, so two saves of
            // the same key can never both succeed, and an existing object is never overwritten. (No HEAD-then-PUT.)
            IfNoneMatch = "*",
            // The caller owns the stream: it is not closed, and it is read from its current position, as the contract says.
            AutoCloseStream = false,
            AutoResetStreamPosition = false,
        };
        request.Metadata.Add(SaveIdMetadataKey, saveId);

        try
        {
            // One PUT: S3 stores the whole object or nothing, so there is never a partly written object.
            await _client.PutObjectAsync(request, cancellationToken);
        }
        catch (AmazonS3Exception exception) when (IsConditionalWriteRefusal(exception))
        {
            await HandleRefusedCreateAsync(key, saveId, exception);
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            // The PUT was started, so it may have stored the object even though the call failed. A final answer proves
            // nothing about earlier attempts: the SDK may have retried after a first attempt that succeeded but whose
            // answer was lost, and the retry then failed with a timeout, a server error or a 4xx (even 403). So after
            // EVERY failed PUT the object is checked, and removed only if it carries this save's id. The contract says
            // a failed save leaves nothing behind that it wrote. (Checks before the PUT, such as an invalid key, a
            // disposed storage or an already cancelled request, happen above and send nothing, so nothing is checked.)
            await RemoveOwnObjectAsync(key, saveId);

            // The original failure is what the caller sees; the clean-up never replaces it.
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw ToStorageException("save", exception);
        }
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        PhotoFileNames.EnsureValid(key);
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            // Deleting a key that does not exist is not an error in S3 (the same idempotent behaviour as Local).
            await _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucketName, Key = key }, cancellationToken);
        }
        catch (AmazonS3Exception exception) when (IsMissingObject(exception))
        {
            // Some S3-compatible services answer "no such key"; it is already gone.
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw ToStorageException("delete", exception);
        }
    }

    public void Dispose()
    {
        // Only the first call releases the client.
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _client.Dispose();
        }
    }

    // S3 refused the create because an object with this key exists (412), or because another conditional write of the
    // same key was in progress at the same moment (409 ConditionalRequestConflict). Neither alone proves a collision:
    // the SDK may have retried our own PUT whose first answer was lost, and then S3 refuses the retry because of the
    // object WE created. The save id decides.
    private async Task HandleRefusedCreateAsync(string key, string saveId, AmazonS3Exception refusal)
    {
        switch (await FindOwnerAsync(key, saveId))
        {
            case Owner.ThisSave:
                // Our own first attempt stored the whole object; the save succeeded.
                return;

            case Owner.SomeoneElse:
                // A real collision. The existing object is left exactly as it is.
                throw new PhotoFileAlreadyExistsException(key);

            case Owner.Nobody:
                // No object at the moment of the check. That does not prove that a delayed attempt of this save cannot
                // still complete later (it would then be an orphan; see RemoveOwnObjectAsync).
                throw new PhotoStorageException($"S3 storage could not save a photo file: a conflicting write of the same key was in progress ({Describe(refusal)}). Nothing was stored when this was checked.");

            default:
                _logger.LogWarning("After a refused S3 save of {Key}, it could not be checked whether this save stored the object; if it did, the object is left in storage.", key);
                throw new PhotoStorageException($"S3 storage could not save a photo file, and the result could not be confirmed ({Describe(refusal)}).");
        }
    }

    // Best effort after a failed save. Deletes the object only if it carries this save's id, so an object that existed
    // before, or that another save created, is never deleted; if ownership cannot be established, nothing is deleted.
    // Uses no cancellation token (a cancelled upload must still clean up); the client's timeout and retry limit bound
    // it. Never throws, so it cannot hide the original error.
    //
    // Limits (orphans, never wrong deletions):
    // - "Nobody" only means no object existed at the moment of the check. A delayed attempt of this save can still
    //   complete afterwards; its object then stays (an orphan with a random key that no photo row uses).
    // - HEAD and DELETE are two requests, not one atomic step. The DELETE is safe because this application has the
    //   bucket to itself: every write is a conditional create (nothing can replace an existing object) and the key is
    //   new and random and not yet in any photo row (admin deletion cannot touch it). A bucket that other programs or
    //   people can write to breaks this assumption, and such a writer could delete our object and create its own in
    //   between; the bucket must therefore not be writable by anyone else.
    private async Task RemoveOwnObjectAsync(string key, string saveId)
    {
        var owner = await FindOwnerAsync(key, saveId);

        if (owner is Owner.Nobody or Owner.SomeoneElse)
        {
            return;
        }

        if (owner == Owner.Unknown)
        {
            _logger.LogWarning("An S3 save of {Key} failed, and storage could not be checked; an object may be left in storage.", key);
            return;
        }

        try
        {
            await _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucketName, Key = key }, CancellationToken.None);
        }
        catch (Exception exception)
        {
            _logger.LogWarning("An S3 object {Key} written by a failed save could not be removed and was left in storage ({S3Error}).", key, Describe(exception));
        }
    }

    private enum Owner { Nobody, ThisSave, SomeoneElse, Unknown }

    private async Task<Owner> FindOwnerAsync(string key, string saveId)
    {
        try
        {
            var metadata = await _client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = _bucketName, Key = key }, CancellationToken.None);
            return metadata.Metadata[SaveIdMetadataKey] == saveId ? Owner.ThisSave : Owner.SomeoneElse;
        }
        catch (AmazonS3Exception exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return Owner.Nobody;
        }
        catch (Exception)
        {
            // Any other failure of the check: ownership is unknown, and an unknown object is never deleted.
            return Owner.Unknown;
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
    }

    // "No such key" only. A missing bucket is also 404, but with the code NoSuchBucket, and it is a storage failure.
    private static bool IsMissingObject(AmazonS3Exception exception)
    {
        return exception.StatusCode == HttpStatusCode.NotFound && exception.ErrorCode == "NoSuchKey";
    }

    // Only these two answers belong to the conditional create. Any other 409 (or 412) code is an ordinary failure.
    private static bool IsConditionalWriteRefusal(AmazonS3Exception exception)
    {
        return exception.StatusCode == HttpStatusCode.PreconditionFailed && exception.ErrorCode is "PreconditionFailed" or null or ""
            || exception.StatusCode == HttpStatusCode.Conflict && exception.ErrorCode == "ConditionalRequestConflict";
    }

    // The exceptions S3 requests can fail with. Everything else (programming errors) is not translated.
    private static bool IsStorageFailure(Exception exception)
    {
        return exception is AmazonServiceException or AmazonClientException or HttpRequestException or IOException
            or SocketException or TimeoutException or OperationCanceledException;
    }

    private static PhotoStorageException ToStorageException(string action, Exception exception)
    {
        var reason = exception switch
        {
            AmazonS3Exception { ErrorCode: "NoSuchBucket" } => "the bucket does not exist",
            AmazonServiceException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized } => "access was denied (check the S3 credentials and permissions)",
            AmazonServiceException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout } => "the service is busy or did not answer in time",
            AmazonServiceException service when (int)service.StatusCode >= 500 => "the service is unavailable",
            AmazonServiceException service when (int)service.StatusCode >= 400 => "the request was refused",
            OperationCanceledException or TimeoutException => "the service did not answer in time",
            _ => "the service could not be reached",
        };

        return new PhotoStorageException($"S3 storage could not {action} a photo file: {reason} ({Describe(exception)}).");
    }

    // A short, safe description for messages and logs: the S3 error code and HTTP status, or the kind of failure.
    // Never the SDK message, an address, a key id or a request signature.
    private static string Describe(Exception exception)
    {
        if (exception is AmazonServiceException service && (int)service.StatusCode != 0)
        {
            var code = service.ErrorCode is { Length: > 0 and <= 64 } c && c.All(char.IsAsciiLetterOrDigit) ? c : "no error code";
            return $"{code}, HTTP {(int)service.StatusCode}";
        }

        return exception switch
        {
            OperationCanceledException or TimeoutException => "timeout",
            _ when IsStorageFailure(exception) => "network error",
            _ => "unexpected error",
        };
    }
}

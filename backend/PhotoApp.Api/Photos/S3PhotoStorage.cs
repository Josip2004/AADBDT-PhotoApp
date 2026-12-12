using System.Net;
using System.Net.Sockets;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace PhotoApp.Api.Photos;

public sealed class S3PhotoStorage : IPhotoStorage, IDisposable
{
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
            return null;
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw ToStorageException("read", exception);
        }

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
            IfNoneMatch = "*",
            AutoCloseStream = false,
            AutoResetStreamPosition = false,
        };
        request.Metadata.Add(SaveIdMetadataKey, saveId);

        try
        {
            await _client.PutObjectAsync(request, cancellationToken);
        }
        catch (AmazonS3Exception exception) when (IsConditionalWriteRefusal(exception))
        {
            await HandleRefusedCreateAsync(key, saveId, exception);
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            await RemoveOwnObjectAsync(key, saveId);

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
            await _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucketName, Key = key }, cancellationToken);
        }
        catch (AmazonS3Exception exception) when (IsMissingObject(exception))
        {
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw ToStorageException("delete", exception);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _client.Dispose();
        }
    }

    private async Task HandleRefusedCreateAsync(string key, string saveId, AmazonS3Exception refusal)
    {
        switch (await FindOwnerAsync(key, saveId))
        {
            case Owner.ThisSave:
                return;

            case Owner.SomeoneElse:
                throw new PhotoFileAlreadyExistsException(key);

            case Owner.Nobody:
                throw new PhotoStorageException($"S3 storage could not save a photo file: a conflicting write of the same key was in progress ({Describe(refusal)}). Nothing was stored when this was checked.");

            default:
                _logger.LogWarning("After a refused S3 save of {Key}, it could not be checked whether this save stored the object; if it did, the object is left in storage.", key);
                throw new PhotoStorageException($"S3 storage could not save a photo file, and the result could not be confirmed ({Describe(refusal)}).");
        }
    }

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
            return Owner.Unknown;
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);
    }

    private static bool IsMissingObject(AmazonS3Exception exception)
    {
        return exception.StatusCode == HttpStatusCode.NotFound && exception.ErrorCode == "NoSuchKey";
    }

    private static bool IsConditionalWriteRefusal(AmazonS3Exception exception)
    {
        return exception.StatusCode == HttpStatusCode.PreconditionFailed && exception.ErrorCode is "PreconditionFailed" or null or ""
            || exception.StatusCode == HttpStatusCode.Conflict && exception.ErrorCode == "ConditionalRequestConflict";
    }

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

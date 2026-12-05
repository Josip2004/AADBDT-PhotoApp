using Amazon.S3.Model;

namespace PhotoApp.Api.Photos;

// The stream S3PhotoStorage.OpenReadAsync returns. It reads the object straight from the S3 response (nothing is
// loaded into memory first) and OWNS that response. Disposing this stream disposes the response exactly once; the
// response in turn disposes its own ResponseStream (the SDK's GetObjectResponse owns it), which releases the HTTP
// connection. So the underlying stream is never disposed twice. The caller owns this stream, as the reader contract says.
// It can only be read forward, like a network stream; the existing callers (File(...) and the image processor) only
// read it from the beginning to the end.
public sealed class S3ObjectReadStream : Stream
{
    private readonly GetObjectResponse _response;
    private readonly Stream _content;
    private int _disposed;

    public S3ObjectReadStream(GetObjectResponse response)
    {
        _response = response;
        _content = response.ResponseStream ?? Stream.Null;
    }

    public override bool CanRead => Volatile.Read(ref _disposed) == 0;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => _content.Read(buffer, offset, count);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        _content.ReadAsync(buffer, offset, count, cancellationToken);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        _content.ReadAsync(buffer, cancellationToken);

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        // Only the first call releases the response (Dispose and DisposeAsync both end here).
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _response.Dispose();
        }

        base.Dispose(disposing);
    }
}

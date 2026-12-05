namespace PhotoApp.Api.Photos;

// Read-only access to stored photo files.
// Downloads and the image endpoints only need to read files, so they depend on this small interface
// instead of the whole storage, which can also save and delete files.
//
// Contract (every storage provider must behave like this):
// - The key must be valid (PhotoFileNames.IsValidKey); otherwise InvalidPhotoKeyException is thrown.
// - A missing file returns null. Only "not found" is reported as null.
// - Any other problem (no permission, disk or network failure) throws PhotoStorageException,
//   so an outage is never mistaken for a missing file.
// - Cancellation throws OperationCanceledException; it is never turned into PhotoStorageException.
// - The returned stream starts at the beginning of the file. The CALLER owns it and must dispose it
//   (in a controller, File(stream, ...) does that after the response has been sent).
public interface IPhotoFileReader
{
    Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default);
}

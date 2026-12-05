namespace PhotoApp.Api.Photos;

// Saving new photo files, and nothing else. Only the upload needs it.
//
// Contract:
// - The key must be valid; otherwise InvalidPhotoKeyException is thrown.
// - A file is never overwritten. If the key already exists, PhotoFileAlreadyExistsException is thrown and
//   the existing file is left exactly as it was.
// - The content is read from its CURRENT position to the end. The caller rewinds it first if needed.
//   The storage does NOT dispose the content stream; the caller still owns it.
// - When SaveAsync returns normally, the whole file is stored. When it throws (PhotoStorageException,
//   OperationCanceledException or anything else), the storage has already removed whatever it had
//   partly written, so the caller must treat the key as NOT created by this call.
//   (If that internal removal itself fails, the partial file is logged as a leftover.)
// - contentType is the MIME type, for example "image/png". Local files do not need it; S3 stores it with the object.
public interface IPhotoFileWriter
{
    Task SaveAsync(string key, Stream content, string contentType, CancellationToken cancellationToken = default);
}

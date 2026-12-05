namespace PhotoApp.Api.Photos;

// Deleting stored photo files, and nothing else.
// Photo deletion only needs this, so it depends on this small interface
// instead of the whole storage, which can also save and read files.
//
// Contract:
// - The key must be valid; otherwise InvalidPhotoKeyException is thrown.
// - Deleting a file that does not exist does nothing (no error).
// - A file that exists but cannot be deleted throws PhotoStorageException.
// - Cancellation throws OperationCanceledException. Callers that must clean up (for example after a
//   failed upload) pass CancellationToken.None, so a cancelled request still removes its files.
public interface IPhotoFileDeleter
{
    Task DeleteAsync(string key, CancellationToken cancellationToken = default);
}

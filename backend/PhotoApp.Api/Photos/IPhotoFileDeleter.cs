namespace PhotoApp.Api.Photos;

// Deleting stored photo files, and nothing else.
// Photo deletion only needs this, so it depends on this small interface
// instead of all of PhotoStorage, which can also create and read files.
public interface IPhotoFileDeleter
{
    // Does nothing if the file is already missing. Throws IOException or
    // UnauthorizedAccessException if the file exists but cannot be deleted.
    void Delete(string relativePath);
}

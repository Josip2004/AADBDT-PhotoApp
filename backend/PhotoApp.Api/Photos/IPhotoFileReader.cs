namespace PhotoApp.Api.Photos;

// Read-only access to stored photo files.
// Downloading only needs to read files, so it depends on this small interface
// instead of all of PhotoStorage, which can also create and delete files.
public interface IPhotoFileReader
{
    // Returns null if the file does not exist or the path leads outside the storage root.
    Stream? OpenRead(string relativePath);
}

namespace PhotoApp.Api.Photos;

// The folder for temporary files of uploads. An uploaded image is first encoded into a temporary file
// (so a large image does not have to be held in memory), and only then saved to photo storage.
//
// PhotoUpload:TempPath sets the folder (relative paths start at the content root). Without it, a
// "PhotoApp-uploads" folder in the system's temp folder is used. The folder may never be the photo storage
// folder or inside it, so a temporary file can never be mistaken for, or collide with, a stored photo.
// It also may not be a symbolic link or junction: a link could lead into the storage folder although its own
// path looks different, so only a real folder is used.
public sealed class UploadTempFolder
{
    private readonly string _path;

    public UploadTempFolder(IConfiguration configuration, IWebHostEnvironment environment)
    {
        var configuredPath = configuration["PhotoUpload:TempPath"];

        _path = string.IsNullOrWhiteSpace(configuredPath)
            ? Path.Combine(Path.GetTempPath(), "PhotoApp-uploads")
            : Path.GetFullPath(Path.Combine(environment.ContentRootPath, configuredPath));
        _path = Path.TrimEndingDirectorySeparator(_path);

        var storageRoot = LocalPhotoStorage.ResolveRootPath(configuration, environment);

        if (IsSameOrInside(_path, storageRoot))
        {
            throw new InvalidOperationException("PhotoUpload:TempPath must not be the photo storage folder or a folder inside it.");
        }

        RefuseLink();
    }

    // A new, empty temporary file with a random name, opened for reading and writing.
    // CreateNew never opens an existing file. DeleteOnClose makes the operating system delete the file as soon
    // as the stream is disposed, after success, failure or cancellation alike (and also if the process ends).
    public FileStream CreateFile()
    {
        Directory.CreateDirectory(_path);
        RefuseLink();   // checked again here, in case the folder was replaced by a link after startup
        var file = Path.Combine(_path, $"upload-{Guid.NewGuid():N}.tmp");

        return new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, bufferSize: 81920,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous);
    }

    private void RefuseLink()
    {
        if (Directory.Exists(_path) && File.GetAttributes(_path).HasFlag(FileAttributes.ReparsePoint))
        {
            throw new InvalidOperationException("PhotoUpload:TempPath must be a real folder, not a symbolic link or junction.");
        }
    }

    private static bool IsSameOrInside(string path, string folder)
    {
        return string.Equals(path, folder, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}

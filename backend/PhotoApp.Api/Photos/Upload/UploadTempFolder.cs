namespace PhotoApp.Api.Photos;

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

    public FileStream CreateFile()
    {
        Directory.CreateDirectory(_path);
        RefuseLink();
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

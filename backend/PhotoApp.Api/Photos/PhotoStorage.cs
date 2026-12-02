namespace PhotoApp.Api.Photos;

// Local file storage. Files are saved under one root folder that is never served directly.
public class PhotoStorage : IPhotoFileReader, IPhotoFileDeleter
{
    private readonly string _rootPath;

    public PhotoStorage(IConfiguration configuration, IWebHostEnvironment environment)
    {
        var configuredPath = configuration["PhotoStorage:RootPath"] ?? "uploads";
        _rootPath = Path.GetFullPath(Path.Combine(environment.ContentRootPath, configuredPath));
    }

    public string CreateRelativePath(string format)
    {
        Directory.CreateDirectory(_rootPath);
        return $"{Guid.NewGuid():N}.{format.ToLowerInvariant()}";
    }

    // The thumbnail is found from the photo's own file name, so it needs no database column.
    public static string GetThumbnailRelativePath(string storedFilePath)
    {
        return $"{Path.GetFileNameWithoutExtension(storedFilePath)}_thumb.jpg";
    }

    // Returns null if the path would lead outside the storage root.
    public string? GetFullPath(string relativePath)
    {
        var fullPath = Path.GetFullPath(Path.Combine(_rootPath, relativePath));
        var isInsideRoot = fullPath.StartsWith(_rootPath + Path.DirectorySeparatorChar, StringComparison.Ordinal);

        return isInsideRoot ? fullPath : null;
    }

    public Stream? OpenRead(string relativePath)
    {
        var fullPath = GetFullPath(relativePath);

        if (fullPath is null)
        {
            return null;
        }

        try
        {
            return new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public void Delete(string relativePath)
    {
        var fullPath = GetFullPath(relativePath);

        if (fullPath is not null)
        {
            File.Delete(fullPath);
        }
    }
}

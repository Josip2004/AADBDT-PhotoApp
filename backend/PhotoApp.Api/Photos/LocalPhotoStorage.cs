namespace PhotoApp.Api.Photos;

// Photo storage in one local folder (PhotoStorage:RootPath, default "uploads" next to the application).
// The folder is never served directly: files are only sent by the API after it has found the photo row.
// Follows the contract written in IPhotoFileReader, IPhotoFileWriter and IPhotoFileDeleter.
//
// Protection against reaching other files:
// 1. Keys are checked by PhotoFileNames: one flat file name, no folders, no "..", no drive or device names.
// 2. The full path is checked again to lie directly inside the root folder.
// 3. A stored entry that is a symbolic link or junction (a "reparse point") is never read or deleted,
//    so a link placed in the folder cannot lead to a file elsewhere. Saving uses CreateNew, which fails
//    on any existing entry, links included, so a link is never written through either.
// Limitation: the link check and the open are two steps. Someone who can already create links inside the
// uploads folder could swap a file in between. That requires write access to the server's folder, which
// would already be a compromise of the server; this class does not try to defend against it.
public sealed class LocalPhotoStorage : IPhotoStorage
{
    private const int BufferSize = 81920;

    private readonly string _rootPath;
    private readonly ILogger<LocalPhotoStorage> _logger;

    public LocalPhotoStorage(IConfiguration configuration, IWebHostEnvironment environment, ILogger<LocalPhotoStorage> logger)
    {
        _rootPath = ResolveRootPath(configuration, environment);
        _logger = logger;
    }

    // Unchanged from the old PhotoStorage: PhotoStorage:RootPath, relative to the content root, default "uploads".
    public static string ResolveRootPath(IConfiguration configuration, IWebHostEnvironment environment)
    {
        var configuredPath = configuration["PhotoStorage:RootPath"] ?? "uploads";
        // Without a trailing separator, so "uploads" and "uploads\" mean the same folder.
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(environment.ContentRootPath, configuredPath)));
    }

    public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default)
    {
        var fullPath = GetFullPath(key);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            if (!TryGetAttributes(fullPath, out var attributes))
            {
                return Task.FromResult<Stream?>(null);
            }

            RefuseLinksAndFolders(attributes, "read");

            Stream stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);
            return Task.FromResult<Stream?>(stream);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // Deleted between the check and the open: still simply "not found".
            return Task.FromResult<Stream?>(null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PhotoStorageException("A stored photo file could not be read.", exception);
        }
    }

    public async Task SaveAsync(string key, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        var fullPath = GetFullPath(key);
        cancellationToken.ThrowIfCancellationRequested();

        FileStream output;

        try
        {
            Directory.CreateDirectory(_rootPath);
            // CreateNew: fails if anything (a file, a folder or a link) already has this name, so nothing is overwritten.
            output = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
        }
        // Something already has this name: a file (IOException), or on Windows a folder or junction, for which CreateNew
        // fails with UnauthorizedAccessException. Only when an entry really exists is it a collision; a permission
        // problem on a name that does not exist stays a storage failure (next catch).
        catch (Exception exception) when ((exception is IOException or UnauthorizedAccessException) && TryGetAttributes(fullPath, out _))
        {
            throw new PhotoFileAlreadyExistsException(key, exception);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PhotoStorageException("A photo file could not be created in storage.", exception);
        }

        // From here on the file exists and was created by this call. If anything goes wrong it is removed again,
        // so a failed save never leaves a partial file and never touches a file that existed before.
        var completed = false;

        try
        {
            await using (output)
            {
                await content.CopyToAsync(output, BufferSize, cancellationToken);
                await output.FlushAsync(cancellationToken);
            }

            completed = true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PhotoStorageException("A photo file could not be written to storage.", exception);
        }
        finally
        {
            if (!completed)
            {
                RemovePartialFile(fullPath, key);
            }
        }
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        var fullPath = GetFullPath(key);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            if (!TryGetAttributes(fullPath, out var attributes))
            {
                return Task.CompletedTask;
            }

            RefuseLinksAndFolders(attributes, "delete");
            File.Delete(fullPath);
            return Task.CompletedTask;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PhotoStorageException("A stored photo file could not be deleted.", exception);
        }
    }

    // The key is checked first; then the full path must lie directly inside the root folder.
    private string GetFullPath(string key)
    {
        PhotoFileNames.EnsureValid(key);

        var fullPath = Path.GetFullPath(Path.Combine(_rootPath, key));

        if (!string.Equals(Path.GetDirectoryName(fullPath), _rootPath, StringComparison.Ordinal))
        {
            throw new InvalidPhotoKeyException("the key leads outside the storage folder");
        }

        return fullPath;
    }

    // False if nothing exists with this name. Does not follow links, so a link is seen as a link.
    private static bool TryGetAttributes(string fullPath, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(fullPath);
            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            attributes = default;
            return false;
        }
    }

    private static void RefuseLinksAndFolders(FileAttributes attributes, string operation)
    {
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new PhotoStorageException($"Refused to {operation} a stored entry that is a symbolic link or junction.");
        }

        if (attributes.HasFlag(FileAttributes.Directory))
        {
            throw new PhotoStorageException($"Refused to {operation} a stored entry that is a folder.");
        }
    }

    // Best effort. Runs after a failed or cancelled save, so it must not throw and hide the original error.
    private void RemovePartialFile(string fullPath, string key)
    {
        try
        {
            File.Delete(fullPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "A partly written photo file {Key} could not be removed and was left in storage.", key);
        }
    }
}

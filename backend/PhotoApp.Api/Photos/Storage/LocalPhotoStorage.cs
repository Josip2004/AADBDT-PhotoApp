namespace PhotoApp.Api.Photos;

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

    public static string ResolveRootPath(IConfiguration configuration, IWebHostEnvironment environment)
    {
        var configuredPath = configuration["PhotoStorage:RootPath"] ?? "uploads";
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
            output = new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
        }
        catch (Exception exception) when ((exception is IOException or UnauthorizedAccessException) && TryGetAttributes(fullPath, out _))
        {
            throw new PhotoFileAlreadyExistsException(key, exception);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PhotoStorageException("A photo file could not be created in storage.", exception);
        }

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

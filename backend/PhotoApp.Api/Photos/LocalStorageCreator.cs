namespace PhotoApp.Api.Photos;

// Factory Method pattern: the concrete creator for local folder storage.
// It knows the Local settings (PhotoStorage:RootPath, relative to the content root, default "uploads"),
// checks them, and creates the concrete product, a LocalPhotoStorage.
// Checking writes nothing: the folder may not exist yet, it is created by the first upload (as before).
public sealed class LocalStorageCreator : PhotoStorageCreator
{
    private readonly IConfiguration _configuration;
    private readonly IWebHostEnvironment _environment;
    private readonly ILoggerFactory _loggerFactory;

    public LocalStorageCreator(IConfiguration configuration, IWebHostEnvironment environment, ILoggerFactory loggerFactory)
        : base(loggerFactory.CreateLogger<PhotoStorageCreator>())
    {
        _configuration = configuration;
        _environment = environment;
        _loggerFactory = loggerFactory;
    }

    public override string ProviderName => StorageProviderSettings.Local;

    protected override IPhotoStorage CreateStorage()
    {
        // Not set means the default "uploads". Set but empty would mean the application's own folder, which is
        // certainly a mistake, so it is refused.
        var configuredPath = _configuration["PhotoStorage:RootPath"];

        if (configuredPath is not null && string.IsNullOrWhiteSpace(configuredPath))
        {
            throw new PhotoStorageConfigurationException("PhotoStorage:RootPath is set but empty.");
        }

        string rootPath;

        try
        {
            rootPath = LocalPhotoStorage.ResolveRootPath(_configuration, _environment);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new PhotoStorageConfigurationException("PhotoStorage:RootPath is not a valid folder path.", exception);
        }

        if (File.Exists(rootPath))
        {
            throw new PhotoStorageConfigurationException("PhotoStorage:RootPath must be a folder, but it names an existing file.");
        }

        return new LocalPhotoStorage(_configuration, _environment, _loggerFactory.CreateLogger<LocalPhotoStorage>());
    }
}

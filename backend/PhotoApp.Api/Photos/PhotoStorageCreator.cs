namespace PhotoApp.Api.Photos;

public abstract class PhotoStorageCreator
{
    private readonly ILogger _logger;

    protected PhotoStorageCreator(ILogger logger)
    {
        _logger = logger;
    }

    public abstract string ProviderName { get; }

    public IPhotoStorage CreateConfiguredStorage()
    {
        IPhotoStorage storage;

        try
        {
            storage = CreateStorage();
        }
        catch (PhotoStorageConfigurationException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new PhotoStorageConfigurationException($"The {ProviderName} photo storage could not be set up.", exception);
        }

        _logger.LogInformation("Photo storage provider: {StorageProvider}", ProviderName);
        return storage;
    }

    protected abstract IPhotoStorage CreateStorage();
}

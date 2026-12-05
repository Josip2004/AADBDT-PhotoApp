namespace PhotoApp.Api.Photos;

// Factory Method pattern (GoF): the abstract Creator.
//   Product:            IPhotoStorage
//   Concrete products:  LocalPhotoStorage, S3PhotoStorage
//   Creator:            PhotoStorageCreator (this class)
//   Concrete creators:  LocalStorageCreator (creates LocalPhotoStorage), S3StorageCreator (creates S3PhotoStorage)
//   Factory method:     CreateStorage()
//
// CreateConfiguredStorage() is the creator's own operation. It is the same for every provider: it asks the
// subclass for the product through the factory method, makes sure the startup error is always a clear
// PhotoStorageConfigurationException, and logs which provider is used. It never knows which concrete class the
// subclass creates, and the rest of the application only ever sees IPhotoStorage.
//
// Which concrete creator is used is decided once, at startup, in PhotoStorageServiceCollectionExtensions
// (provider selection). That small switch is not the pattern; the pattern is this class and its subclasses.
public abstract class PhotoStorageCreator
{
    private readonly ILogger _logger;

    protected PhotoStorageCreator(ILogger logger)
    {
        _logger = logger;
    }

    // The provider's name for the startup log: "Local" or "S3". Never a path, an address or a secret.
    public abstract string ProviderName { get; }

    // Called once by dependency injection; the application then keeps this one storage object.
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
            // An unexpected error while setting up the provider (for example a path the system cannot use).
            // The message stays general; the details are in the inner exception.
            throw new PhotoStorageConfigurationException($"The {ProviderName} photo storage could not be set up.", exception);
        }

        _logger.LogInformation("Photo storage provider: {StorageProvider}", ProviderName);
        return storage;
    }

    // The factory method: each concrete creator checks its own settings and creates its own storage.
    protected abstract IPhotoStorage CreateStorage();
}

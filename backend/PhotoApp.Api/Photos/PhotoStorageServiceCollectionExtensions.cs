namespace PhotoApp.Api.Photos;

public static class PhotoStorageServiceCollectionExtensions
{
    // Registers the photo storage chosen by Storage:Provider (see StorageProviderSettings).
    // Used by Program.cs and by the test harnesses, so the tests use exactly the application's registrations.
    //
    // 1. Provider selection: picks the concrete creator. This switch is NOT the Factory Method pattern; it only
    //    decides, once at startup, which creator the application uses. A wrong value stops the application here.
    //    The provider's own settings (RootPath, or the Storage:S3 section) are checked by its creator, when the storage
    //    is created; Program.cs does that at startup, before the database is used.
    // 2. Factory Method: the chosen creator creates the storage (PhotoStorageCreator.CreateConfiguredStorage).
    // 3. One storage object serves IPhotoStorage and its three parts, so readers, the writer and the deleter always
    //    use the same storage. Each class asks only for the part it needs (Interface Segregation). Nothing outside
    //    this method knows which provider is used.
    public static IServiceCollection AddPhotoStorage(this IServiceCollection services, IConfiguration configuration)
    {
        switch (StorageProviderSettings.Read(configuration))
        {
            case StorageProviderSettings.Local:
                services.AddSingleton<PhotoStorageCreator, LocalStorageCreator>();
                break;

            case StorageProviderSettings.S3:
                services.AddSingleton<PhotoStorageCreator, S3StorageCreator>();
                break;
        }

        // A singleton made by a factory delegate: the container creates it once and disposes it when the application
        // stops, if the storage is disposable (S3PhotoStorage releases its S3 client there). Each of the four
        // registrations below may dispose the same object, so a storage's Dispose must be safe to call several times.
        services.AddSingleton<IPhotoStorage>(provider => provider.GetRequiredService<PhotoStorageCreator>().CreateConfiguredStorage());

        services.AddSingleton<IPhotoFileReader>(provider => provider.GetRequiredService<IPhotoStorage>());
        services.AddSingleton<IPhotoFileWriter>(provider => provider.GetRequiredService<IPhotoStorage>());
        services.AddSingleton<IPhotoFileDeleter>(provider => provider.GetRequiredService<IPhotoStorage>());
        return services;
    }
}

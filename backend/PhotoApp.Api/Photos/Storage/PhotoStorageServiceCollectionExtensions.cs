namespace PhotoApp.Api.Photos;

public static class PhotoStorageServiceCollectionExtensions
{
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

        services.AddSingleton<IPhotoStorage>(provider => provider.GetRequiredService<PhotoStorageCreator>().CreateConfiguredStorage());

        services.AddSingleton<IPhotoFileReader>(provider => provider.GetRequiredService<IPhotoStorage>());
        services.AddSingleton<IPhotoFileWriter>(provider => provider.GetRequiredService<IPhotoStorage>());
        services.AddSingleton<IPhotoFileDeleter>(provider => provider.GetRequiredService<IPhotoStorage>());
        return services;
    }
}

namespace PhotoApp.Api.Photos;

public static class StorageProviderSettings
{
    public const string ConfigurationKey = "Storage:Provider";
    public const string Local = "Local";
    public const string S3 = "S3";

    public static string Read(IConfiguration configuration)
    {
        var value = configuration[ConfigurationKey];

        if (value is null)
        {
            return Local;
        }

        var name = value.Trim();

        if (name.Length == 0)
        {
            throw new PhotoStorageConfigurationException(
                $"{ConfigurationKey} is set but empty. Set it to {Local} or {S3}, or remove it to use the default ({Local}).");
        }

        if (name.Equals(Local, StringComparison.OrdinalIgnoreCase))
        {
            return Local;
        }

        if (name.Equals(S3, StringComparison.OrdinalIgnoreCase))
        {
            return S3;
        }

        throw new PhotoStorageConfigurationException(
            $"{ConfigurationKey} has an unsupported value. Supported values: {Local}, {S3}.");
    }
}

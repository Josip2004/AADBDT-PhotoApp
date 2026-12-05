namespace PhotoApp.Api.Photos;

// Which storage provider the whole application uses: the setting Storage:Provider. It is read once, at startup.
//   not set                      -> Local (the default; the application behaves exactly as before Step 9B.3)
//   "Local", "local", " LOCAL "  -> Local (upper or lower case and spaces around the name do not matter)
//   "S3", "s3", " s3 "           -> S3 (Step 9B.4; its settings are in the Storage:S3 section, see S3StorageCreator)
//   set but empty                -> startup error
//   any other value              -> startup error
// A value that is set but wrong is never replaced by Local, so a mistake cannot silently store photos elsewhere.
// The choice is application-wide and is made at startup. Switching providers does not move any photos: a photo whose
// object is not in the newly selected storage is not available until its file is copied there.
// The error messages never repeat the configured value.
public static class StorageProviderSettings
{
    public const string ConfigurationKey = "Storage:Provider";
    public const string Local = "Local";
    public const string S3 = "S3";

    // Returns Local or S3.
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

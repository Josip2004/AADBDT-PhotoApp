namespace PhotoApp.Api.Photos;

// The storage could not do what was asked, for example no permission, a full disk or an unreachable S3 service.
// Every storage provider uses this type, so callers do not depend on file-system or cloud exceptions. The message
// never contains file contents or credentials. LocalPhotoStorage keeps the original file-system error as the inner
// exception for the server log; S3PhotoStorage does not keep the SDK exception (its message could contain addresses
// or request details) and puts only the S3 error code and HTTP status into the message.
public class PhotoStorageException : Exception
{
    public PhotoStorageException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

// Saving was refused because a file with this key already exists. Nothing was changed.
public class PhotoFileAlreadyExistsException : PhotoStorageException
{
    public PhotoFileAlreadyExistsException(string key, Exception? innerException = null)
        : base($"A stored file with the key '{key}' already exists.", innerException)
    {
    }
}

// The storage settings are wrong, found at startup (Storage:Provider, PhotoStorage:RootPath, Storage:S3). The application does
// not start. The message names the setting but never repeats its value, so no path or secret is printed.
// It is not a PhotoStorageException: that type is for operations that fail while the application runs.
public class PhotoStorageConfigurationException : Exception
{
    public PhotoStorageConfigurationException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

// The key breaks the rules in PhotoFileNames. This is a wrong argument, not a storage failure,
// so it is an ArgumentException and not a PhotoStorageException.
public class InvalidPhotoKeyException : ArgumentException
{
    public InvalidPhotoKeyException(string reason) : base($"Invalid photo storage key: {reason}.")
    {
    }
}

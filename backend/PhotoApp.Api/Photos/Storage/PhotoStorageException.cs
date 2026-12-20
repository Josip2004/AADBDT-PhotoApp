namespace PhotoApp.Api.Photos;

public class PhotoStorageException : Exception
{
    public PhotoStorageException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

public class PhotoFileAlreadyExistsException : PhotoStorageException
{
    public PhotoFileAlreadyExistsException(string key, Exception? innerException = null)
        : base($"A stored file with the key '{key}' already exists.", innerException)
    {
    }
}

public class PhotoStorageConfigurationException : Exception
{
    public PhotoStorageConfigurationException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}

public class InvalidPhotoKeyException : ArgumentException
{
    public InvalidPhotoKeyException(string reason) : base($"Invalid photo storage key: {reason}.")
    {
    }
}

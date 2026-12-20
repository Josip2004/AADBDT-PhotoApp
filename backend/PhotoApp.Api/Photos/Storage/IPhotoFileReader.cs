namespace PhotoApp.Api.Photos;

public interface IPhotoFileReader
{
    Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default);
}

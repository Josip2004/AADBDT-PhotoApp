namespace PhotoApp.Api.Photos;

public interface IPhotoFileDeleter
{
    Task DeleteAsync(string key, CancellationToken cancellationToken = default);
}

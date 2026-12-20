namespace PhotoApp.Api.Photos;

public interface IPhotoFileWriter
{
    Task SaveAsync(string key, Stream content, string contentType, CancellationToken cancellationToken = default);
}

namespace PhotoApp.Api.Photos;

public interface IPhotoStorage : IPhotoFileReader, IPhotoFileWriter, IPhotoFileDeleter
{
}

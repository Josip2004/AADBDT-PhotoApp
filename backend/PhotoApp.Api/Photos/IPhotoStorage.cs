namespace PhotoApp.Api.Photos;

// The complete photo storage: read, save and delete. A storage provider (LocalPhotoStorage or S3PhotoStorage)
// implements this one interface. Classes that use the storage still ask only for the small part they need
// (IPhotoFileReader, IPhotoFileWriter or IPhotoFileDeleter), so they do not depend on what they do not use.
public interface IPhotoStorage : IPhotoFileReader, IPhotoFileWriter, IPhotoFileDeleter
{
}

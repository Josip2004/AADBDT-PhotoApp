namespace PhotoApp.Api.Photos;

// Public addresses of photo files. Responses use these instead of storage paths.
public static class PhotoUrls
{
    public static string Image(int photoId)
    {
        return $"/api/photos/{photoId}/image";
    }

    public static string Thumbnail(int photoId)
    {
        return $"/api/photos/{photoId}/thumbnail";
    }
}

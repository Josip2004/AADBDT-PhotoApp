namespace PhotoApp.Api.Photos;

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

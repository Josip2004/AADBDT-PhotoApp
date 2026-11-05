namespace PhotoApp.Api.Models;

// Links one photo to one hashtag. The key on both columns prevents duplicates on a photo.
public class PhotoHashtag
{
    public int PhotoId { get; set; }

    public int HashtagId { get; set; }
}

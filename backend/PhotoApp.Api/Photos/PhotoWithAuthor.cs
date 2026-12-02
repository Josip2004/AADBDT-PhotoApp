using PhotoApp.Api.Models;

namespace PhotoApp.Api.Photos;

// A photo together with the author name that is shown for it (see PhotoQueryService.WithCurrentAuthor).
// Used only inside database queries.
public class PhotoWithAuthor
{
    public Photo Photo { get; set; } = null!;

    public string Author { get; set; } = "";
}

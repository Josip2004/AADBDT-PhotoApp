using PhotoApp.Api.Models;

namespace PhotoApp.Api.Photos;

public class PhotoWithAuthor
{
    public Photo Photo { get; set; } = null!;

    public string Author { get; set; } = "";
}

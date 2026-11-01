using Microsoft.AspNetCore.Mvc;

namespace PhotoApp.Api.Controllers;

[ApiController]
[Route("api/[controller]")] // -> /api/photos
public class PhotosController : ControllerBase
{
    // Hardcoded sample data for now, so the frontend has something to display.
    private static readonly List<Photo> Photos =
    [
        new Photo { Id = 1, Description = "Sunset over the city", Author = "Josip" },
        new Photo { Id = 2, Description = "Cat sleeping on a laptop", Author = "Ana" }
    ];

    // GET /api/photos
    [HttpGet]
    public IEnumerable<Photo> GetPhotos()
    {
        return Photos;
    }
}

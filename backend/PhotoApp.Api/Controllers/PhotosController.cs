using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Data;
using PhotoApp.Api.DTOs;
using PhotoApp.Api.Models;
using PhotoApp.Api.Photos;

namespace PhotoApp.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class PhotosController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly PhotoUploadService _photoUploadService;
    private readonly PhotoStorage _storage;
    private readonly PhotoQueryService _photoQueryService;
    private readonly PhotoEditService _photoEditService;

    public PhotosController(
        AppDbContext context,
        UserManager<ApplicationUser> userManager,
        PhotoUploadService photoUploadService,
        PhotoStorage storage,
        PhotoQueryService photoQueryService,
        PhotoEditService photoEditService)
    {
        _context = context;
        _userManager = userManager;
        _photoUploadService = photoUploadService;
        _storage = storage;
        _photoQueryService = photoQueryService;
        _photoEditService = photoEditService;
    }

    [HttpGet]
    public async Task<List<PhotoResponse>> GetPhotos()
    {
        // This endpoint is public. GetUserId returns null unless a valid token was sent.
        return await _photoQueryService.GetLatestAsync(_userManager.GetUserId(User));
    }

    [HttpGet("search")]
    public async Task<ActionResult<PhotoSearchResponse>> SearchPhotos([FromQuery] PhotoSearchRequest request)
    {
        var error = PhotoQueryService.ValidateSearch(request);

        if (error is not null)
        {
            return BadRequest(error);
        }

        return await _photoQueryService.SearchAsync(request, _userManager.GetUserId(User));
    }

    [HttpPost]
    [Authorize]
    public async Task<ActionResult<Photo>> CreatePhoto(CreatePhotoRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Description) || string.IsNullOrWhiteSpace(request.Author))
        {
            return BadRequest("Description and author are required.");
        }

        var photo = new Photo
        {
            Description = request.Description,
            Author = request.Author
        };

        _context.Photos.Add(photo);
        await _context.SaveChangesAsync();

        return Created($"/api/photos/{photo.Id}", photo);
    }

    [HttpPost("upload")]
    [Authorize]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(PhotoUploadService.MaxRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = PhotoUploadService.MaxRequestBytes)]
    public async Task<IActionResult> UploadPhoto([FromForm] PhotoUploadRequest request)
    {
        var user = await _userManager.GetUserAsync(User);

        if (user is null)
        {
            return Unauthorized();
        }

        // The gallery is public, so show only the part of the email before the @.
        var author = user.Email?.Split('@')[0] ?? "Unknown";

        var result = await _photoUploadService.UploadAsync(user.Id, author, request);

        if (result.Photo is null)
        {
            return StatusCode(result.StatusCode, result.Error);
        }

        return Created(result.Photo.ImageUrl, result.Photo);
    }

    [HttpPut("{id:int}")]
    [Authorize]
    public async Task<IActionResult> EditPhoto(int id, PhotoEditRequest request)
    {
        // The user always comes from the token, never from the request body.
        var userId = _userManager.GetUserId(User);

        if (userId is null)
        {
            return Unauthorized();
        }

        var result = await _photoEditService.EditAsync(id, userId, request);

        if (result.Error is not null)
        {
            return StatusCode(result.StatusCode, result.Error);
        }

        return Ok(await _photoQueryService.GetByIdAsync(id, userId));
    }

    [HttpGet("{id:int}/image")]
    public async Task<IActionResult> GetPhotoImage(int id)
    {
        var photo = await _context.Photos.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);

        if (photo?.StoredFilePath is null || photo.StoredFormat is null)
        {
            return NotFound();
        }

        return ServeFile(photo.StoredFilePath, ImageProcessor.GetMimeType(photo.StoredFormat));
    }

    [HttpGet("{id:int}/thumbnail")]
    public async Task<IActionResult> GetPhotoThumbnail(int id)
    {
        var photo = await _context.Photos.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);

        if (photo?.StoredFilePath is null || photo.StoredFormat is null)
        {
            return NotFound();
        }

        var thumbnailPath = PhotoStorage.GetThumbnailRelativePath(photo.StoredFilePath);
        var fullThumbnailPath = _storage.GetFullPath(thumbnailPath);

        if (fullThumbnailPath is not null && System.IO.File.Exists(fullThumbnailPath))
        {
            return ServeFile(thumbnailPath, ImageProcessor.GetMimeType(ImageProcessor.ThumbnailFormat));
        }

        // Photos uploaded before thumbnails existed have no thumbnail file, so send the full image.
        return ServeFile(photo.StoredFilePath, ImageProcessor.GetMimeType(photo.StoredFormat));
    }

    private IActionResult ServeFile(string relativePath, string mimeType)
    {
        var fullPath = _storage.GetFullPath(relativePath);

        if (fullPath is null || !System.IO.File.Exists(fullPath))
        {
            return NotFound();
        }

        // Stops browsers from treating the file as anything other than an image.
        Response.Headers.XContentTypeOptions = "nosniff";

        return PhysicalFile(fullPath, mimeType);
    }
}

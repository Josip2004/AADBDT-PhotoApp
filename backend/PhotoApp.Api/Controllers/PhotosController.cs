using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Data;
using PhotoApp.Api.Activity;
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
    // Image endpoints only read stored files, so they get only the reader part of the storage.
    private readonly IPhotoFileReader _fileReader;
    private readonly PhotoQueryService _photoQueryService;
    private readonly PhotoEditService _photoEditService;
    private readonly PhotoDeleteService _photoDeleteService;
    private readonly PhotoDownloadService _photoDownloadService;
    private readonly ILogger<PhotosController> _logger;

    public PhotosController(
        AppDbContext context,
        UserManager<ApplicationUser> userManager,
        PhotoUploadService photoUploadService,
        IPhotoFileReader fileReader,
        PhotoQueryService photoQueryService,
        PhotoEditService photoEditService,
        PhotoDeleteService photoDeleteService,
        PhotoDownloadService photoDownloadService,
        ILogger<PhotosController> logger)
    {
        _context = context;
        _userManager = userManager;
        _photoUploadService = photoUploadService;
        _fileReader = fileReader;
        _photoQueryService = photoQueryService;
        _photoEditService = photoEditService;
        _photoDeleteService = photoDeleteService;
        _photoDownloadService = photoDownloadService;
        _logger = logger;
    }

    [HttpGet]
    [LogActivity(ActivityActions.PhotoGallery)]
    public async Task<List<PhotoResponse>> GetPhotos()
    {
        return await _photoQueryService.GetLatestAsync(_userManager.GetUserId(User));
    }

    [HttpGet("search")]
    [LogActivity(ActivityActions.PhotoSearch)]
    public async Task<ActionResult<PhotoSearchResponse>> SearchPhotos([FromQuery] PhotoSearchRequest request)
    {
        var error = PhotoQueryService.ValidateSearch(request);

        // Only which filters were used, not the typed search text.
        ActivityContext.SetDetails(HttpContext, DescribeSearch(request));

        if (error is not null)
        {
            return BadRequest(error);
        }

        return await _photoQueryService.SearchAsync(request, _userManager.GetUserId(User));
    }

    private static string DescribeSearch(PhotoSearchRequest request)
    {
        var filters = new List<string>();

        if (request.Hashtag is not null) filters.Add("hashtag");
        if (request.Author is not null) filters.Add("author");
        if (request.MinSize is not null || request.MaxSize is not null) filters.Add("size");
        if (request.DateFrom is not null || request.DateTo is not null) filters.Add("date");

        var used = filters.Count == 0 ? "none" : string.Join(", ", filters);
        return $"Filters: {used}; page {request.Page}";
    }

    // Photos are created only by uploading an image. The old text-only endpoint (POST /api/photos)
    // was removed, because it had no package limits and accepted any author name.
    // Text-only photos created before that still exist and are shown and managed as before.
    [HttpPost("upload")]
    [LogActivity(ActivityActions.PhotoUpload)]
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

        var result = await _photoUploadService.UploadAsync(user.Id, author, request, HttpContext.RequestAborted);

        if (result.Photo is null)
        {
            // The error is a short message written by the application, for example a package limit.
            ActivityContext.SetDetails(HttpContext, result.Error);
            return StatusCode(result.StatusCode, result.Error);
        }

        ActivityContext.SetTarget(HttpContext, ActivityTargets.Photo, result.Photo.Id.ToString());
        ActivityContext.SetDetails(HttpContext, $"Stored as {result.Photo.StoredFormat}, {result.Photo.StoredFileSizeBytes} bytes");

        return Created(result.Photo.ImageUrl, result.Photo);
    }

    [HttpPut("{id:int}")]
    [LogActivity(ActivityActions.PhotoEdit, ActivityTargets.Photo)]
    [Authorize]
    public async Task<IActionResult> EditPhoto(int id, PhotoEditRequest request)
    {
        var userId = _userManager.GetUserId(User);

        if (userId is null)
        {
            return Unauthorized();
        }

        var result = await _photoEditService.EditAsync(id, userId, request);

        if (result.Error is not null)
        {
            ActivityContext.SetDetails(HttpContext, result.Error);
            return StatusCode(result.StatusCode, result.Error);
        }

        return Ok(await _photoQueryService.GetByIdAsync(id, userId));
    }

    // The owner deletes their own photo. Who the owner is comes from the database (Photo.OwnerId) and who the user
    // is comes from the login token, never from the request. Administrators delete other users' photos through
    // DELETE /api/admin/photos/{id}; both use PhotoDeleteService, so the deletion rules are the same.
    [HttpDelete("{id:int}")]
    [LogActivity(ActivityActions.PhotoDelete, ActivityTargets.Photo)]
    [Authorize]
    public async Task<IActionResult> DeletePhoto(int id)
    {
        var userId = _userManager.GetUserId(User);

        if (userId is null)
        {
            return Unauthorized();
        }

        var result = await _photoDeleteService.DeleteAsync(id, userId);

        if (result.Error is not null)
        {
            ActivityContext.SetDetails(HttpContext, result.Error);
            return StatusCode(result.StatusCode, result.Error);
        }

        return NoContent();
    }

    [HttpGet("{id:int}/image")]
    [LogActivity(ActivityActions.PhotoImage, ActivityTargets.Photo)]
    public async Task<IActionResult> GetPhotoImage(int id)
    {
        var photo = await _context.Photos.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);

        if (photo?.StoredFilePath is null || photo.StoredFormat is null)
        {
            return NotFound();
        }

        var content = await OpenStoredFileAsync(id, photo.StoredFilePath);

        return content is null ? NotFound() : SendImage(content, ImageProcessor.GetMimeType(photo.StoredFormat));
    }

    [HttpGet("{id:int}/thumbnail")]
    [LogActivity(ActivityActions.PhotoThumbnail, ActivityTargets.Photo)]
    public async Task<IActionResult> GetPhotoThumbnail(int id)
    {
        var photo = await _context.Photos.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);

        if (photo?.StoredFilePath is null || photo.StoredFormat is null)
        {
            return NotFound();
        }

        if (!PhotoFileNames.IsValidKey(photo.StoredFilePath))
        {
            return InvalidStoredKey(id);
        }

        var thumbnail = await OpenStoredFileAsync(id, PhotoFileNames.ThumbnailKey(photo.StoredFilePath));

        if (thumbnail is not null)
        {
            return SendImage(thumbnail, ImageProcessor.GetMimeType(ImageProcessor.ThumbnailFormat));
        }

        // Only a MISSING thumbnail falls back to the full image. A storage failure is an exception (500), not a fallback.
        ActivityContext.SetDetails(HttpContext, "No thumbnail file, the full image was sent instead");

        var content = await OpenStoredFileAsync(id, photo.StoredFilePath);

        return content is null ? NotFound() : SendImage(content, ImageProcessor.GetMimeType(photo.StoredFormat));
    }

    // Public: anyone can download the stored file exactly as it was saved.
    [HttpGet("{id:int}/download")]
    [LogActivity(ActivityActions.PhotoDownloadOriginal, ActivityTargets.Photo)]
    [AllowAnonymous]
    public async Task<IActionResult> DownloadPhoto(int id)
    {
        return SendDownload(await _photoDownloadService.GetOriginalAsync(id, HttpContext.RequestAborted));
    }

    // Public: downloads a resized, filtered or converted copy. The stored file stays unchanged.
    [HttpGet("{id:int}/download/processed")]
    [LogActivity(ActivityActions.PhotoDownloadProcessed, ActivityTargets.Photo)]
    [AllowAnonymous]
    public async Task<IActionResult> DownloadProcessedPhoto(int id, [FromQuery] PhotoDownloadRequest request)
    {
        var error = PhotoDownloadService.Validate(request);

        // The chosen options are numbers, a format and two yes/no values, so they are safe to save.
        ActivityContext.SetDetails(HttpContext,
            $"Width {request.Width?.ToString() ?? "-"}, height {request.Height?.ToString() ?? "-"}, format {request.Format?.Trim().ToUpperInvariant() ?? "original"}, sepia {request.Sepia == true}, blur {request.Blur == true}");

        if (error is not null)
        {
            return BadRequest(error);
        }

        return SendDownload(await _photoDownloadService.GetProcessedAsync(id, request, HttpContext.RequestAborted));
    }

    // Sends the file as an attachment, so the browser saves it instead of opening it.
    // A logged 200 means the file was sent, not that the user saved or opened it.
    private IActionResult SendDownload(PhotoDownloadResult result)
    {
        if (result.Content is null)
        {
            ActivityContext.SetDetails(HttpContext, result.Error);
            return StatusCode(result.StatusCode, result.Error);
        }

        Response.Headers.XContentTypeOptions = "nosniff";

        return File(result.Content, result.ContentType, result.FileName);
    }

    // Null if the file is missing (or the stored key is invalid, which is logged). A storage failure is NOT caught:
    // it becomes the general 500 answer, so an outage is never reported as 404.
    private async Task<Stream?> OpenStoredFileAsync(int photoId, string key)
    {
        if (!PhotoFileNames.IsValidKey(key))
        {
            _logger.LogWarning("Photo {PhotoId} has an invalid storage key; its file is treated as missing.", photoId);
            return null;
        }

        return await _fileReader.OpenReadAsync(key, HttpContext.RequestAborted);
    }

    private NotFoundResult InvalidStoredKey(int photoId)
    {
        _logger.LogWarning("Photo {PhotoId} has an invalid storage key; its file is treated as missing.", photoId);
        return NotFound();
    }

    // Sends the image inline (not as a download), like PhysicalFile did before. File(stream, ...) sends the stream
    // and then disposes it, also if the client disconnects. For a seekable stream, such as a local file, the
    // Content-Length header is set as before.
    private FileStreamResult SendImage(Stream content, string mimeType)
    {
        Response.Headers.XContentTypeOptions = "nosniff";

        return File(content, mimeType);
    }
}

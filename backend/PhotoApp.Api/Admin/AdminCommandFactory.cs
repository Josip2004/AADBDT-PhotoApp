using Microsoft.AspNetCore.Identity;
using PhotoApp.Api.Admin.Commands;
using PhotoApp.Api.Data;
using PhotoApp.Api.DTOs;
using PhotoApp.Api.Models;
using PhotoApp.Api.Photos;
using PhotoApp.Api.Subscription;

namespace PhotoApp.Api.Admin;

// Command pattern: the Client.
// Creates each concrete command and gives it its receivers (the objects that do the real work).
// The controller only says which command it wants, so it does not need to know the receivers.
// Adding a command means adding one class and one method here. Existing commands do not change.
public class AdminCommandFactory
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly AppDbContext _context;
    private readonly SubscriptionService _subscriptionService;
    private readonly PhotoEditService _photoEditService;
    private readonly IPhotoFileDeleter _fileDeleter;
    private readonly ILoggerFactory _loggerFactory;

    public AdminCommandFactory(
        UserManager<ApplicationUser> userManager,
        AppDbContext context,
        SubscriptionService subscriptionService,
        PhotoEditService photoEditService,
        IPhotoFileDeleter fileDeleter,
        ILoggerFactory loggerFactory)
    {
        _userManager = userManager;
        _context = context;
        _subscriptionService = subscriptionService;
        _photoEditService = photoEditService;
        _fileDeleter = fileDeleter;
        _loggerFactory = loggerFactory;
    }

    public IAdminCommand UpdateUser(string userId, AdminUpdateUserRequest request)
    {
        return new UpdateUserCommand(userId, request, _userManager, _context, _subscriptionService);
    }

    public IAdminCommand ChangePackage(string userId, string package)
    {
        return new ChangePackageCommand(userId, package, _subscriptionService);
    }

    public IAdminCommand EditPhoto(int photoId, PhotoEditRequest request)
    {
        return new EditPhotoCommand(photoId, request, _photoEditService);
    }

    public IAdminCommand DeletePhoto(int photoId)
    {
        return new DeletePhotoCommand(photoId, _context, _fileDeleter, _loggerFactory.CreateLogger<DeletePhotoCommand>());
    }
}

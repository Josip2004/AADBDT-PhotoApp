using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using PhotoApp.Api.DTOs;
using PhotoApp.Api.Models;
using PhotoApp.Api.Subscription;

namespace PhotoApp.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class SubscriptionController : ControllerBase
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SubscriptionService _subscriptionService;

    public SubscriptionController(UserManager<ApplicationUser> userManager, SubscriptionService subscriptionService)
    {
        _userManager = userManager;
        _subscriptionService = subscriptionService;
    }

    [HttpGet]
    public async Task<IActionResult> GetSubscription()
    {
        var userId = _userManager.GetUserId(User);

        if (userId is null)
        {
            return Unauthorized();
        }

        var subscription = await _subscriptionService.GetSubscriptionAsync(userId);

        if (subscription is null)
        {
            return Unauthorized();
        }

        return Ok(subscription);
    }

    [HttpPost("change")]
    public async Task<IActionResult> ChangePackage(ChangePackageRequest request)
    {
        var userId = _userManager.GetUserId(User);

        if (userId is null)
        {
            return Unauthorized();
        }

        var error = await _subscriptionService.RequestChangeAsync(userId, request.Package);

        if (error is not null)
        {
            return BadRequest(error);
        }

        return Ok(await _subscriptionService.GetSubscriptionAsync(userId));
    }
}

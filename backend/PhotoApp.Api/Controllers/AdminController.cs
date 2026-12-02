using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PhotoApp.Api.Activity;
using PhotoApp.Api.Admin;
using PhotoApp.Api.DTOs;

namespace PhotoApp.Api.Controllers;

// Administrator endpoints. The role is checked here on the server for every request,
// so hiding buttons in the frontend is never what protects these actions.
// No token: 401. A token without the Admin role: 403.
// Administrators keep all normal user endpoints, because those only need a logged-in user.
//
// This class only handles HTTP: it reads the request, picks a query or a command,
// and turns the result into a response. The work itself is done by the query services and commands.
[ApiController]
[Route("api/admin")]
[Authorize(Roles = AdminRole)]
public class AdminController : ControllerBase
{
    public const string AdminRole = "Admin";

    private readonly AdminUserQueryService _userQueries;
    private readonly AdminPhotoQueryService _photoQueries;
    private readonly AdminCommandFactory _commands;
    private readonly AdminCommandInvoker _invoker;
    private readonly AdminActivityQueryService _activityQueries;
    private readonly AdminUserStatisticsService _statistics;

    public AdminController(
        AdminUserQueryService userQueries,
        AdminPhotoQueryService photoQueries,
        AdminCommandFactory commands,
        AdminCommandInvoker invoker,
        AdminActivityQueryService activityQueries,
        AdminUserStatisticsService statistics)
    {
        _userQueries = userQueries;
        _photoQueries = photoQueries;
        _commands = commands;
        _invoker = invoker;
        _activityQueries = activityQueries;
        _statistics = statistics;
    }

    [HttpGet("users")]
    [LogActivity(ActivityActions.AdminUsersList)]
    public async Task<ActionResult<AdminPagedResponse<AdminUserResponse>>> GetUsers([FromQuery] AdminUserListRequest request)
    {
        var error = AdminUserQueryService.ValidateList(request);

        if (error is not null)
        {
            return BadRequest(error);
        }

        return await _userQueries.GetUsersAsync(request);
    }

    [HttpGet("users/{id}")]
    [LogActivity(ActivityActions.AdminUserView, ActivityTargets.User)]
    public async Task<ActionResult<AdminUserResponse>> GetUser(string id)
    {
        var user = await _userQueries.GetUserAsync(id);

        return user is null ? NotFound("User not found.") : user;
    }

    // Read-only. The request is logged under the administrator who asked, with this user only as the target,
    // so it never counts as one of this user's own activities.
    [HttpGet("users/{id}/statistics")]
    [LogActivity(ActivityActions.AdminUserStatistics, ActivityTargets.User)]
    public async Task<ActionResult<AdminUserStatisticsResponse>> GetUserStatistics(string id)
    {
        var statistics = await _statistics.GetStatisticsAsync(id);

        return statistics is null ? NotFound("User not found.") : statistics;
    }

    [HttpPut("users/{id}")]
    [LogActivity(ActivityActions.AdminUserUpdate, ActivityTargets.User)]
    public async Task<IActionResult> UpdateUser(string id, AdminUpdateUserRequest request)
    {
        var result = await _invoker.ExecuteAsync(_commands.UpdateUser(id, request));

        if (!result.Succeeded)
        {
            return CommandFailed(result);
        }

        // The new email is not written to the log. The target user ID identifies the account.
        ActivityContext.SetDetails(HttpContext, "Email and user name changed");

        return Ok(await _userQueries.GetUserAsync(id));
    }

    [HttpPut("users/{id}/package")]
    [LogActivity(ActivityActions.AdminUserPackageChange, ActivityTargets.User)]
    public async Task<IActionResult> ChangePackage(string id, ChangePackageRequest request)
    {
        var result = await _invoker.ExecuteAsync(_commands.ChangePackage(id, request.Package));

        if (!result.Succeeded)
        {
            return CommandFailed(result);
        }

        ActivityContext.SetDetails(HttpContext, $"Package set to {request.Package}, active immediately");

        return Ok(await _userQueries.GetUserAsync(id));
    }

    [HttpGet("photos")]
    [LogActivity(ActivityActions.AdminPhotosList)]
    public async Task<ActionResult<AdminPagedResponse<AdminPhotoResponse>>> GetPhotos([FromQuery] AdminPhotoListRequest request)
    {
        var error = AdminPhotoQueryService.ValidateList(request);

        if (error is not null)
        {
            return BadRequest(error);
        }

        return await _photoQueries.GetPhotosAsync(request);
    }

    [HttpPut("photos/{id:int}")]
    [LogActivity(ActivityActions.AdminPhotoEdit, ActivityTargets.Photo)]
    public async Task<IActionResult> EditPhoto(int id, PhotoEditRequest request)
    {
        var result = await _invoker.ExecuteAsync(_commands.EditPhoto(id, request));

        return result.Succeeded ? Ok(await _photoQueries.GetPhotoAsync(id)) : CommandFailed(result);
    }

    [HttpDelete("photos/{id:int}")]
    [LogActivity(ActivityActions.AdminPhotoDelete, ActivityTargets.Photo)]
    public async Task<IActionResult> DeletePhoto(int id)
    {
        var result = await _invoker.ExecuteAsync(_commands.DeletePhoto(id));

        return result.Succeeded ? NoContent() : CommandFailed(result);
    }

    // The activity list is read-only. There are no endpoints that change or delete log records.
    // Reading the list is itself logged once, after the list was read, so it cannot log itself again.
    [HttpGet("activities")]
    [LogActivity(ActivityActions.AdminActivitiesList)]
    public async Task<ActionResult<AdminPagedResponse<AdminActivityResponse>>> GetActivities([FromQuery] AdminActivityListRequest request)
    {
        var error = AdminActivityQueryService.ValidateList(request);

        if (error is not null)
        {
            return BadRequest(error);
        }

        return await _activityQueries.GetActivitiesAsync(request);
    }

    // The command's error is a short, safe message, so it is also saved as the activity details.
    private IActionResult CommandFailed(AdminCommandResult result)
    {
        ActivityContext.SetDetails(HttpContext, result.Error);
        return StatusCode(result.StatusCode, result.Error);
    }
}

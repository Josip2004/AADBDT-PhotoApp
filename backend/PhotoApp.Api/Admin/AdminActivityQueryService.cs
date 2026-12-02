using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Activity;
using PhotoApp.Api.Data;
using PhotoApp.Api.DTOs;
using PhotoApp.Api.Photos;

namespace PhotoApp.Api.Admin;

// Read-only access to the activity log for administrators.
// There is deliberately no way to change or delete log records through the API.
public class AdminActivityQueryService
{
    private const int MaxUserIdLength = 450;

    private readonly AppDbContext _context;

    public AdminActivityQueryService(AppDbContext context)
    {
        _context = context;
    }

    // Returns an error message, or null if the filters are valid.
    public static string? ValidateList(AdminActivityListRequest request)
    {
        if (request.UserId is not null && (request.UserId.Length > MaxUserIdLength || request.UserId.Any(char.IsControl)))
        {
            return "User ID is not valid.";
        }

        if (request.Action is not null && !ActivityActions.All.Contains(request.Action))
        {
            return "Unknown action.";
        }

        if (request.ActorRole is not null && !ActorRoles.All.Contains(request.ActorRole))
        {
            return "Actor role must be Anonymous, User, Admin or System.";
        }

        if (!PhotoQueryService.IsValidDate(request.DateFrom) || !PhotoQueryService.IsValidDate(request.DateTo))
        {
            return "Dates must be between the years 2000 and 2100.";
        }

        if (request.DateFrom is not null && request.DateTo is not null
            && PhotoQueryService.ToUtc(request.DateFrom.Value) > PhotoQueryService.ToUtc(request.DateTo.Value))
        {
            return "Start date cannot be after end date.";
        }

        return AdminUserQueryService.ValidatePage(request);
    }

    public async Task<AdminPagedResponse<AdminActivityResponse>> GetActivitiesAsync(AdminActivityListRequest request)
    {
        var query = _context.ActivityLogs.AsQueryable();

        if (!string.IsNullOrWhiteSpace(request.UserId))
        {
            query = query.Where(activity => activity.UserId == request.UserId);
        }

        if (request.Action is not null)
        {
            query = query.Where(activity => activity.Action == request.Action);
        }

        if (request.ActorRole is not null)
        {
            query = query.Where(activity => activity.ActorRole == request.ActorRole);
        }

        if (request.IsSuccessful is not null)
        {
            query = query.Where(activity => activity.IsSuccessful == request.IsSuccessful);
        }

        if (request.DateFrom is not null)
        {
            var dateFrom = PhotoQueryService.ToUtc(request.DateFrom.Value);
            query = query.Where(activity => activity.TimestampUtc >= dateFrom);
        }

        if (request.DateTo is not null)
        {
            var dateTo = PhotoQueryService.ToUtc(request.DateTo.Value);

            // A date without a time, like 2026-12-01, includes that whole day (same rule as photo search).
            if (dateTo.TimeOfDay == TimeSpan.Zero)
            {
                var nextDay = dateTo.AddDays(1);
                query = query.Where(activity => activity.TimestampUtc < nextDay);
            }
            else
            {
                query = query.Where(activity => activity.TimestampUtc <= dateTo);
            }
        }

        var totalCount = await query.CountAsync();

        // Newest first. Id breaks ties, so records with the same time always come in the same order.
        var items = await query
            .OrderByDescending(activity => activity.TimestampUtc)
            .ThenByDescending(activity => activity.Id)
            .Skip((request.Page - 1) * request.PageSize)
            .Take(request.PageSize)
            .Select(activity => new AdminActivityResponse
            {
                Id = activity.Id,
                TimestampUtc = activity.TimestampUtc,
                UserId = activity.UserId,
                ActorEmail = _context.Users.Where(u => u.Id == activity.UserId).Select(u => u.Email).FirstOrDefault(),
                ActorRole = activity.ActorRole,
                Action = activity.Action,
                IsSuccessful = activity.IsSuccessful,
                StatusCode = activity.StatusCode,
                TargetType = activity.TargetType,
                TargetId = activity.TargetId,
                Details = activity.Details
            })
            .ToListAsync();

        return new AdminPagedResponse<AdminActivityResponse>
        {
            Items = items,
            Page = request.Page,
            PageSize = request.PageSize,
            TotalCount = totalCount,
            TotalPages = (int)Math.Ceiling(totalCount / (double)request.PageSize)
        };
    }
}

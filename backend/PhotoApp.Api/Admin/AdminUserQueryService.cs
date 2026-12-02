using Microsoft.EntityFrameworkCore;
using PhotoApp.Api.Data;
using PhotoApp.Api.DTOs;
using PhotoApp.Api.Models;
using PhotoApp.Api.Photos;

namespace PhotoApp.Api.Admin;

// Read-only user queries for administrators. Changes are made by commands, not here.
public class AdminUserQueryService
{
    public const int MaxSearchLength = 256;

    private readonly AppDbContext _context;

    public AdminUserQueryService(AppDbContext context)
    {
        _context = context;
    }

    // Returns an error message, or null if the paging values are valid.
    // Uses the same limits as the public photo search.
    public static string? ValidatePage(AdminPageRequest request)
    {
        if (request.Page < 1 || request.Page > PhotoQueryService.MaxPage)
        {
            return $"Page must be between 1 and {PhotoQueryService.MaxPage}.";
        }

        if (request.PageSize < 1 || request.PageSize > PhotoQueryService.MaxPageSize)
        {
            return $"Page size must be between 1 and {PhotoQueryService.MaxPageSize}.";
        }

        return null;
    }

    public static string? ValidateList(AdminUserListRequest request)
    {
        if (request.Search is not null && (request.Search.Length > MaxSearchLength || request.Search.Any(char.IsControl)))
        {
            return $"Search must be plain text of at most {MaxSearchLength} characters.";
        }

        return ValidatePage(request);
    }

    public async Task<AdminPagedResponse<AdminUserResponse>> GetUsersAsync(AdminUserListRequest request)
    {
        var query = _context.Users.AsQueryable();

        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            // Identity saves upper-case copies of the user name and email, so the search ignores case.
            var search = request.Search.Trim().ToUpperInvariant();
            query = query.Where(u => u.NormalizedUserName!.Contains(search) || u.NormalizedEmail!.Contains(search));
        }

        var totalCount = await query.CountAsync();

        var items = await ToResponses(query
                .OrderBy(u => u.NormalizedEmail)
                .ThenBy(u => u.Id)
                .Skip((request.Page - 1) * request.PageSize)
                .Take(request.PageSize))
            .ToListAsync();

        return new AdminPagedResponse<AdminUserResponse>
        {
            Items = items,
            Page = request.Page,
            PageSize = request.PageSize,
            TotalCount = totalCount,
            TotalPages = (int)Math.Ceiling(totalCount / (double)request.PageSize)
        };
    }

    public async Task<AdminUserResponse?> GetUserAsync(string userId)
    {
        return await ToResponses(_context.Users.Where(u => u.Id == userId)).FirstOrDefaultAsync();
    }

    // A user's own pending change is only saved as active the next time that user uses the app.
    // A pending package whose date has passed is therefore shown as already active,
    // which is what the user would see. Nothing is written here.
    private IQueryable<AdminUserResponse> ToResponses(IQueryable<ApplicationUser> query)
    {
        var now = DateTime.UtcNow;

        return query.Select(u => new AdminUserResponse
        {
            Id = u.Id,
            UserName = u.UserName ?? "",
            Email = u.Email ?? "",
            CurrentPackage = u.PendingPackage != null && u.PendingPackageEffectiveAtUtc <= now ? u.PendingPackage : u.CurrentPackage,
            PendingPackage = u.PendingPackage != null && u.PendingPackageEffectiveAtUtc <= now ? null : u.PendingPackage,
            PendingPackageEffectiveAtUtc = u.PendingPackage != null && u.PendingPackageEffectiveAtUtc <= now ? null : u.PendingPackageEffectiveAtUtc,
            Roles = _context.UserRoles
                .Where(userRole => userRole.UserId == u.Id)
                .Join(_context.Roles, userRole => userRole.RoleId, role => role.Id, (userRole, role) => role.Name!)
                .OrderBy(name => name)
                .ToList()
        });
    }
}

namespace PhotoApp.Api.DTOs;

// GET /api/admin/users. Search matches part of the user name or email.
public class AdminUserListRequest : AdminPageRequest
{
    public string? Search { get; set; }
}

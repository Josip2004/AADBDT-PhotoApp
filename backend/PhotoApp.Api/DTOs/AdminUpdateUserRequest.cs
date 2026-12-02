namespace PhotoApp.Api.DTOs;

// The only profile field an administrator can change. The user name is kept equal to it.
public class AdminUpdateUserRequest
{
    public string? Email { get; set; }
}

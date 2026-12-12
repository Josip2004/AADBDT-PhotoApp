namespace PhotoApp.Api.DTOs;

public class RegisterRequest
{
    public string Email { get; set; } = "";

    public string Password { get; set; } = "";

    public string? Package { get; set; }
}

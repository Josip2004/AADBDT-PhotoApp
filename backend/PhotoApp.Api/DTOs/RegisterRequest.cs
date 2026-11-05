namespace PhotoApp.Api.DTOs;

public class RegisterRequest
{
    public string Email { get; set; } = "";

    public string Password { get; set; } = "";

    // Optional for now: the React form does not send it yet, so missing means FREE.
    public string? Package { get; set; }
}

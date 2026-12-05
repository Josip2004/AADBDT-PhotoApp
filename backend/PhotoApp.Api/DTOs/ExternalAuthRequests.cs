namespace PhotoApp.Api.DTOs;

// Bodies of the external sign-in POST endpoints. Everything else (provider, provider key, email, user, role)
// comes only from the server's encrypted external cookie. Unknown properties are refused, so a body like
// {"package":"PRO","email":"..."} is a bad request, not a quietly ignored one.

// POST /api/auth/external/complete: an empty JSON object, {}.
public class ExternalCompleteRequest
{
}

// POST /api/auth/external/register: {"package":"FREE"|"PRO"|"GOLD"}
public class ExternalRegisterRequest
{
    public string? Package { get; set; }
}

// POST /api/auth/external/link: {"password":"..."}, the password of the existing PhotoApp account.
public class ExternalLinkRequest
{
    public string? Password { get; set; }
}

// Every answer that is not a bearer token: {"status":"registrationRequired"} and so on.
// The bearer token answer has exactly the same format as POST /api/auth/login.
public record ExternalAuthStatusResponse(string Status);

namespace PhotoApp.Api.DTOs;

public class ExternalCompleteRequest
{
}

public class ExternalRegisterRequest
{
    public string? Package { get; set; }
}

public class ExternalLinkRequest
{
    public string? Password { get; set; }
}

public record ExternalAuthStatusResponse(string Status);

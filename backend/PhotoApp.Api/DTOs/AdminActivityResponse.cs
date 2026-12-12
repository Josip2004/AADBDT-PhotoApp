namespace PhotoApp.Api.DTOs;

public class AdminActivityResponse
{
    public long Id { get; set; }

    public DateTime TimestampUtc { get; set; }

    public string? UserId { get; set; }

    public string? ActorEmail { get; set; }

    public string ActorRole { get; set; } = "";

    public string Action { get; set; } = "";

    public bool IsSuccessful { get; set; }

    public int StatusCode { get; set; }

    public string? TargetType { get; set; }

    public string? TargetId { get; set; }

    public string? Details { get; set; }
}

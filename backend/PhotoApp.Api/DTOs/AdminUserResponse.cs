namespace PhotoApp.Api.DTOs;

public class AdminUserResponse
{
    public string Id { get; set; } = "";

    public string UserName { get; set; } = "";

    public string Email { get; set; } = "";

    public string CurrentPackage { get; set; } = "";

    public string? PendingPackage { get; set; }

    public DateTime? PendingPackageEffectiveAtUtc { get; set; }

    public List<string> Roles { get; set; } = new();
}

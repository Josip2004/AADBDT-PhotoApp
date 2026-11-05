using Microsoft.AspNetCore.Identity;

namespace PhotoApp.Api.Models;

public class ApplicationUser : IdentityUser
{
    public string CurrentPackage { get; set; } = "FREE";

    public string? PendingPackage { get; set; }

    public DateTime? PendingPackageEffectiveAtUtc { get; set; }

    public DateTime? LastPackageChangeRequestAtUtc { get; set; }
}

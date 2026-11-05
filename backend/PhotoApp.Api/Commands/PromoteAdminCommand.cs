using Microsoft.AspNetCore.Identity;
using PhotoApp.Api.Models;

namespace PhotoApp.Api.Commands;

// Gives an existing user the Admin role from the command line.
// Usage: dotnet run -- promote-admin user@example.com
public static class PromoteAdminCommand
{
    private const string AdminRole = "Admin";

    public static async Task<int> RunAsync(WebApplication app, string[] args)
    {
        if (!app.Environment.IsDevelopment())
        {
            Console.Error.WriteLine("promote-admin can only be run in the Development environment.");
            return 1;
        }

        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: dotnet run -- promote-admin <email>");
            return 1;
        }

        var email = args[1];

        using var scope = app.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();

        var user = await userManager.FindByEmailAsync(email);

        if (user is null)
        {
            Console.Error.WriteLine($"No user found with email {email}.");
            return 1;
        }

        if (await userManager.IsInRoleAsync(user, AdminRole))
        {
            Console.WriteLine($"{email} is already an Admin.");
            return 0;
        }

        if (!await roleManager.RoleExistsAsync(AdminRole))
        {
            var createRoleResult = await roleManager.CreateAsync(new IdentityRole(AdminRole));

            if (!createRoleResult.Succeeded)
            {
                return PrintErrors(createRoleResult);
            }
        }

        var addToRoleResult = await userManager.AddToRoleAsync(user, AdminRole);

        if (!addToRoleResult.Succeeded)
        {
            return PrintErrors(addToRoleResult);
        }

        Console.WriteLine($"{email} is now an Admin. They must log in again to get a token with the new role.");
        return 0;
    }

    private static int PrintErrors(IdentityResult result)
    {
        foreach (var error in result.Errors)
        {
            Console.Error.WriteLine(error.Description);
        }

        return 1;
    }
}

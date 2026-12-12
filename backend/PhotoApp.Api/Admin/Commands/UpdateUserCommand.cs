using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PhotoApp.Api.Data;
using PhotoApp.Api.DTOs;
using PhotoApp.Api.Models;
using PhotoApp.Api.Subscription;

namespace PhotoApp.Api.Admin.Commands;

public class UpdateUserCommand : IAdminCommand
{
    public const int MaxEmailLength = 256;

    private readonly string _userId;
    private readonly AdminUpdateUserRequest _request;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly AppDbContext _context;
    private readonly SubscriptionService _subscriptionService;

    public UpdateUserCommand(
        string userId,
        AdminUpdateUserRequest request,
        UserManager<ApplicationUser> userManager,
        AppDbContext context,
        SubscriptionService subscriptionService)
    {
        _userId = userId;
        _request = request;
        _userManager = userManager;
        _context = context;
        _subscriptionService = subscriptionService;
    }

    public async Task<AdminCommandResult> ExecuteAsync()
    {
        var email = _request.Email?.Trim() ?? "";
        var validationError = ValidateEmail(email);

        if (validationError is not null)
        {
            return AdminCommandResult.Failed(StatusCodes.Status400BadRequest, validationError);
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();

        await _subscriptionService.LockUserAsync(_userId);

        var user = await _userManager.FindByIdAsync(_userId);

        if (user is null)
        {
            return AdminCommandResult.Failed(StatusCodes.Status404NotFound, "User not found.");
        }

        if (user.Email == email && user.UserName == email)
        {
            return AdminCommandResult.Success();
        }

        user.UserName = email;
        user.Email = email;

        user.EmailConfirmed = false;

        IdentityResult result;

        try
        {
            result = await _userManager.UpdateAsync(user);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return AdminCommandResult.Failed(StatusCodes.Status409Conflict, "This email is already used by another account.");
        }

        if (!result.Succeeded)
        {
            return ToFailedResult(result);
        }

        await _userManager.UpdateSecurityStampAsync(user);

        await transaction.CommitAsync();

        return AdminCommandResult.Success();
    }

    private static string? ValidateEmail(string email)
    {
        if (email.Length == 0)
        {
            return "Email is required.";
        }

        if (email.Length > MaxEmailLength)
        {
            return $"Email can have at most {MaxEmailLength} characters.";
        }

        if (!new EmailAddressAttribute().IsValid(email) || email.Any(char.IsWhiteSpace))
        {
            return "Please enter a valid email address.";
        }

        return null;
    }

    private static AdminCommandResult ToFailedResult(IdentityResult result)
    {
        var codes = result.Errors.Select(error => error.Code).ToList();

        if (codes.Contains(nameof(IdentityErrorDescriber.DuplicateEmail)) || codes.Contains(nameof(IdentityErrorDescriber.DuplicateUserName)))
        {
            return AdminCommandResult.Failed(StatusCodes.Status409Conflict, "This email is already used by another account.");
        }

        if (codes.Contains(nameof(IdentityErrorDescriber.ConcurrencyFailure)))
        {
            return AdminCommandResult.Failed(StatusCodes.Status409Conflict, "The user was changed at the same time. Please try again.");
        }

        if (codes.Contains(nameof(IdentityErrorDescriber.InvalidUserName)))
        {
            return AdminCommandResult.Failed(StatusCodes.Status400BadRequest, "Email can contain only letters, digits and the characters - . _ @ +");
        }

        return AdminCommandResult.Failed(StatusCodes.Status400BadRequest, "Please enter a valid email address.");
    }
}

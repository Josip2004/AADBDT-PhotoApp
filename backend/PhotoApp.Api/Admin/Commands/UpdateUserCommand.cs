using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PhotoApp.Api.Data;
using PhotoApp.Api.DTOs;
using PhotoApp.Api.Models;
using PhotoApp.Api.Subscription;

namespace PhotoApp.Api.Admin.Commands;

// Command pattern: a concrete command. Changes the email of one user.
// Receivers: UserManager (Identity rules, normalized names, uniqueness) and the database (transaction and row lock).
//
// The user name always stays equal to the email. Registration saves them as the same value,
// and login looks the user up by user name using the email the user types, so changing
// only one of them would stop the user from logging in.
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

        // UserManager saves the whole user row, including the package columns.
        // The lock makes package changes and uploads of this user wait until this update ends,
        // so an older package value can never be written back over a newer one.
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

        // Same as UserManager.SetEmailAsync: a new address has not been confirmed yet.
        user.EmailConfirmed = false;

        IdentityResult result;

        try
        {
            // Validates the user name and email, checks that no other user has them,
            // updates the normalized values and saves everything in one statement.
            result = await _userManager.UpdateAsync(user);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another request saved the same email at the same moment. The unique index stopped it.
            return AdminCommandResult.Failed(StatusCodes.Status409Conflict, "This email is already used by another account.");
        }

        if (!result.Succeeded)
        {
            return ToFailedResult(result);
        }

        // Existing refresh tokens contain the old email, so they stop working. The user logs in again.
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

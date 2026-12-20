using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PhotoApp.Api.Activity;
using PhotoApp.Api.Data;
using PhotoApp.Api.Models;
using PhotoApp.Api.Subscription;

namespace PhotoApp.Api.Auth;

public class ExternalLoginService
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SignInManager<ApplicationUser> _signInManager;
    private readonly AppDbContext _context;
    private readonly SubscriptionService _subscriptionService;

    public ExternalLoginService(
        UserManager<ApplicationUser> userManager,
        SignInManager<ApplicationUser> signInManager,
        AppDbContext context,
        SubscriptionService subscriptionService)
    {
        _userManager = userManager;
        _signInManager = signInManager;
        _context = context;
        _subscriptionService = subscriptionService;
    }

    public async Task<ExternalLoginResult> FindAsync(ExternalIdentity identity)
    {
        var linkedUser = await _userManager.FindByLoginAsync(identity.Provider, identity.ProviderKey);

        if (linkedUser is not null)
        {
            return await CheckCanSignInAsync(linkedUser);
        }

        var emailProblem = CheckEmail(identity);

        if (emailProblem is not null)
        {
            return emailProblem;
        }

        var existing = await _userManager.FindByEmailAsync(identity.Email!);

        if (existing is null)
        {
            return ExternalLoginResult.Of(ExternalLoginStatus.RegistrationRequired);
        }

        return ExternalLoginResult.Of(await _userManager.HasPasswordAsync(existing)
            ? ExternalLoginStatus.LinkRequired
            : ExternalLoginStatus.PasswordlessAccountExists);
    }

    public async Task<ExternalLoginResult> RegisterAsync(ExternalIdentity identity, string? package)
    {
        if (package is null || !_subscriptionService.IsValidPackage(package))
        {
            return ExternalLoginResult.Of(ExternalLoginStatus.InvalidPackage);
        }

        var emailProblem = CheckEmail(identity);

        if (emailProblem is not null)
        {
            return emailProblem;
        }

        if (await _userManager.FindByLoginAsync(identity.Provider, identity.ProviderKey) is not null)
        {
            return ExternalLoginResult.Of(ExternalLoginStatus.AlreadyLinked);
        }

        if (await _userManager.FindByEmailAsync(identity.Email!) is { } existing)
        {
            return ExternalLoginResult.Of(await _userManager.HasPasswordAsync(existing)
                ? ExternalLoginStatus.LinkRequired
                : ExternalLoginStatus.PasswordlessAccountExists);
        }

        var user = new ApplicationUser
        {
            UserName = identity.Email,
            Email = identity.Email,
            EmailConfirmed = true,
            CurrentPackage = package
        };

        await using var transaction = await _context.Database.BeginTransactionAsync();

        try
        {
            var created = await _userManager.CreateAsync(user);

            if (!created.Succeeded)
            {
                var status = ClassifyCreateErrors(created);
                await RollBackAsync(transaction);
                return ExternalLoginResult.Of(status);
            }

            var role = await _userManager.AddToRoleAsync(user, ActorRoles.User);

            if (!role.Succeeded)
            {
                throw new InvalidOperationException("The User role could not be assigned.");
            }

            var login = await _userManager.AddLoginAsync(user, new UserLoginInfo(identity.Provider, identity.ProviderKey, identity.Provider));

            if (!login.Succeeded)
            {
                var status = ClassifyAddLoginErrors(login);
                await RollBackAsync(transaction);
                return ExternalLoginResult.Of(status);
            }

            await transaction.CommitAsync();
            return ExternalLoginResult.Of(ExternalLoginStatus.Registered, user);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            await RollBackAsync(transaction);
            return ExternalLoginResult.Of(ExternalLoginStatus.Conflict);
        }
        catch
        {
            _context.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<ExternalLoginResult> LinkAsync(ExternalIdentity identity, string? password)
    {
        var emailProblem = CheckEmail(identity);

        if (emailProblem is not null)
        {
            return emailProblem;
        }

        if (await _userManager.FindByLoginAsync(identity.Provider, identity.ProviderKey) is not null)
        {
            return ExternalLoginResult.Of(ExternalLoginStatus.AlreadyLinked);
        }

        var user = await _userManager.FindByEmailAsync(identity.Email!);

        if (user is null)
        {
            return ExternalLoginResult.Of(ExternalLoginStatus.RegistrationRequired);
        }

        if (string.IsNullOrEmpty(password))
        {
            return ExternalLoginResult.Of(ExternalLoginStatus.WrongPassword);
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();

        try
        {
            await _subscriptionService.LockUserAsync(user.Id);
            await _context.Entry(user).ReloadAsync();

            if (!string.Equals(user.NormalizedEmail, _userManager.NormalizeEmail(identity.Email), StringComparison.Ordinal))
            {
                await RollBackAsync(transaction);
                return ExternalLoginResult.Of(ExternalLoginStatus.AccountChanged);
            }

            if (!await _userManager.HasPasswordAsync(user))
            {
                await RollBackAsync(transaction);
                return ExternalLoginResult.Of(ExternalLoginStatus.PasswordlessAccountExists);
            }

            var existingLogins = await _userManager.GetLoginsAsync(user);

            if (existingLogins.Any(login => login.LoginProvider == identity.Provider))
            {
                await RollBackAsync(transaction);
                return ExternalLoginResult.Of(existingLogins.Any(login => login.LoginProvider == identity.Provider && login.ProviderKey == identity.ProviderKey)
                    ? ExternalLoginStatus.AlreadyLinked
                    : ExternalLoginStatus.ProviderAlreadyLinkedToAccount);
            }

            var check = await _signInManager.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);

            if (!check.Succeeded)
            {
                await transaction.CommitAsync();
                return ExternalLoginResult.Of(check.IsLockedOut ? ExternalLoginStatus.LockedOut
                    : check.IsNotAllowed ? ExternalLoginStatus.NotAllowed
                    : ExternalLoginStatus.WrongPassword);
            }

            var added = await _userManager.AddLoginAsync(user, new UserLoginInfo(identity.Provider, identity.ProviderKey, identity.Provider));

            if (!added.Succeeded)
            {
                var status = ClassifyAddLoginErrors(added);
                await RollBackAsync(transaction);
                return ExternalLoginResult.Of(status);
            }

            await transaction.CommitAsync();
            return ExternalLoginResult.Of(ExternalLoginStatus.Linked, user);
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception))
        {
            await RollBackAsync(transaction);
            return ExternalLoginResult.Of(ExternalLoginStatus.Conflict);
        }
        catch
        {
            _context.ChangeTracker.Clear();
            throw;
        }
    }

    private static ExternalLoginStatus ClassifyCreateErrors(IdentityResult result)
    {
        var codes = result.Errors.Select(error => error.Code).ToList();

        if (codes.Count > 0 && codes.All(code => code is "DuplicateUserName" or "DuplicateEmail"))
        {
            return ExternalLoginStatus.Conflict;
        }

        if (codes.Count > 0 && codes.All(code => code is "InvalidEmail" or "InvalidUserName" or "DuplicateUserName" or "DuplicateEmail"))
        {
            return ExternalLoginStatus.EmailNotAllowed;
        }

        throw UnexpectedIdentityFailure(codes);
    }

    private static ExternalLoginStatus ClassifyAddLoginErrors(IdentityResult result)
    {
        var codes = result.Errors.Select(error => error.Code).ToList();

        if (codes.Count > 0 && codes.All(code => code == "LoginAlreadyAssociated"))
        {
            return ExternalLoginStatus.Conflict;
        }

        throw UnexpectedIdentityFailure(codes);
    }

    private static ExternalLoginException UnexpectedIdentityFailure(IEnumerable<string> codes) =>
        new($"Identity rejected the operation unexpectedly: {string.Join(", ", codes.DefaultIfEmpty("(no code)"))}.");

    private static ExternalLoginResult? CheckEmail(ExternalIdentity identity)
    {
        if (identity.Email is null)
        {
            return ExternalLoginResult.Of(ExternalLoginStatus.EmailUnavailable);
        }

        if (!identity.EmailVerified)
        {
            return ExternalLoginResult.Of(ExternalLoginStatus.EmailNotVerified);
        }

        if (ExternalIdentityValues.IsGitHubNoReply(identity.Email))
        {
            return ExternalLoginResult.Of(ExternalLoginStatus.EmailNotAllowed);
        }

        return null;
    }

    private async Task<ExternalLoginResult> CheckCanSignInAsync(ApplicationUser user)
    {
        if (await _userManager.IsLockedOutAsync(user))
        {
            return ExternalLoginResult.Of(ExternalLoginStatus.LockedOut);
        }

        if (!await _signInManager.CanSignInAsync(user))
        {
            return ExternalLoginResult.Of(ExternalLoginStatus.NotAllowed);
        }

        return ExternalLoginResult.Of(ExternalLoginStatus.SignedIn, user);
    }

    private async Task RollBackAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction)
    {
        await transaction.RollbackAsync();
        _context.ChangeTracker.Clear();
    }

    private static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}

public enum ExternalLoginStatus
{
    SignedIn,
    Registered,
    Linked,

    RegistrationRequired,
    LinkRequired,

    PasswordlessAccountExists,
    EmailUnavailable,
    EmailNotVerified,
    EmailNotAllowed,
    InvalidPackage,
    WrongPassword,
    LockedOut,
    NotAllowed,
    AlreadyLinked,
    ProviderAlreadyLinkedToAccount,
    Conflict,
    AccountChanged,
}

public class ExternalLoginException(string message) : Exception(message);

public sealed record ExternalLoginResult(ExternalLoginStatus Status, ApplicationUser? User)
{
    public bool Succeeded => Status is ExternalLoginStatus.SignedIn or ExternalLoginStatus.Registered or ExternalLoginStatus.Linked;

    public static ExternalLoginResult Of(ExternalLoginStatus status, ApplicationUser? user = null) => new(status, user);
}

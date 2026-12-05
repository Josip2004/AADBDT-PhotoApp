using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PhotoApp.Api.Activity;
using PhotoApp.Api.Data;
using PhotoApp.Api.Models;
using PhotoApp.Api.Subscription;

namespace PhotoApp.Api.Auth;

// What happens after Google or GitHub has identified someone. It works only with an ExternalIdentity that the
// server itself put into the encrypted external cookie; a user ID, email, role or provider key sent by the
// browser is never accepted. It issues no tokens: the endpoint (Step 9A.4) signs the user in afterwards.
//
//   FindAsync      a returning user (found by provider + stable provider key), or what must happen next
//   RegisterAsync  a new account with the chosen package, the User role and the external login, all at once
//   LinkAsync      adds the external login to an existing password account, after the password was checked
//
// Accounts are never linked just because the email addresses match.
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
        // A linked user is found by the stable provider key alone, so a changed or missing provider email
        // does not matter. The PhotoApp email is never changed to follow the provider.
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
            // The user name always equals the email, as for every other account.
            UserName = identity.Email,
            Email = identity.Email,
            // The provider has verified this address (CheckEmail requires it).
            EmailConfirmed = true,
            CurrentPackage = package
        };

        // One transaction: the user, the User role and the external login are saved together or not at all.
        // Two requests at the same time cannot both succeed: the unique user name index (user name = email)
        // and the primary key of AspNetUserLogins (provider + key) stop the second one, which becomes Conflict.
        await using var transaction = await _context.Database.BeginTransactionAsync();

        try
        {
            // No password: this account signs in only through the provider.
            var created = await _userManager.CreateAsync(user);

            if (!created.Succeeded)
            {
                // Only the errors we expect become a normal result. Anything else (also mixed with expected
                // ones) is unexpected: it is thrown, so the transaction rolls back and the caller gets a general error.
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
            // Any other failure: nothing is saved (the transaction is rolled back when it is disposed).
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

        // The account is chosen by the verified provider email, never by anything the browser sends.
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
            // The same row lock as package changes, uploads and the admin email change: they wait for this
            // link to finish, and UserManager never writes an old package value back over a newer one.
            await _subscriptionService.LockUserAsync(user.Id);
            await _context.Entry(user).ReloadAsync();

            // An administrator may have changed this account's email between the lookup above and the lock.
            // Then the verified provider email no longer belongs to this account: link nothing.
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

            // One login per provider per account: a second, different Google account is refused.
            var existingLogins = await _userManager.GetLoginsAsync(user);

            if (existingLogins.Any(login => login.LoginProvider == identity.Provider))
            {
                await RollBackAsync(transaction);
                return ExternalLoginResult.Of(existingLogins.Any(login => login.LoginProvider == identity.Provider && login.ProviderKey == identity.ProviderKey)
                    ? ExternalLoginStatus.AlreadyLinked
                    : ExternalLoginStatus.ProviderAlreadyLinkedToAccount);
            }

            // Identity's own password check, with lockout: failed attempts are counted and, after too many,
            // the account is locked for normal login as well. It also applies Identity's sign-in rules.
            var check = await _signInManager.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);

            if (!check.Succeeded)
            {
                // Commit, so the failed-attempt counter is kept. Nothing else was changed.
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

            // Roles, package and email stay exactly as they were.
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

    // CreateAsync: only duplicates (another request created the same account first) and an address Identity
    // does not accept are normal results. Every error is inspected; one unexpected code makes the whole result unexpected.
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

    // AddLoginAsync: only "this provider identity already belongs to an account" is a normal result.
    private static ExternalLoginStatus ClassifyAddLoginErrors(IdentityResult result)
    {
        var codes = result.Errors.Select(error => error.Code).ToList();

        if (codes.Count > 0 && codes.All(code => code == "LoginAlreadyAssociated"))
        {
            return ExternalLoginStatus.Conflict;
        }

        throw UnexpectedIdentityFailure(codes);
    }

    // Only Identity's error codes, never descriptions, emails or keys. The exception handler shows clients only
    // a general message, so this text is for the server log.
    private static ExternalLoginException UnexpectedIdentityFailure(IEnumerable<string> codes) =>
        new($"Identity rejected the operation unexpectedly: {string.Join(", ", codes.DefaultIfEmpty("(no code)"))}.");

    // A new account or a link needs a verified, usable email. A returning user does not.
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

    // The same rules as a password login: a locked-out user, or one Identity does not allow, is not signed in.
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
        // The tracked entities would still look saved after the rollback.
        _context.ChangeTracker.Clear();
    }

    private static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}

public enum ExternalLoginStatus
{
    // Success
    SignedIn,
    Registered,
    Linked,

    // The next step the user must take
    RegistrationRequired,
    LinkRequired,

    // Refused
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
    // The account's email changed while linking (for example by an administrator): nothing was linked.
    AccountChanged,
}

// Something went wrong that is not a normal outcome. All changes of the operation were rolled back.
public class ExternalLoginException(string message) : Exception(message);

public sealed record ExternalLoginResult(ExternalLoginStatus Status, ApplicationUser? User)
{
    public bool Succeeded => Status is ExternalLoginStatus.SignedIn or ExternalLoginStatus.Registered or ExternalLoginStatus.Linked;

    public static ExternalLoginResult Of(ExternalLoginStatus status, ApplicationUser? user = null) => new(status, user);
}

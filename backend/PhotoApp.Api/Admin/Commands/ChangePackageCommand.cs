using PhotoApp.Api.Subscription;

namespace PhotoApp.Api.Admin.Commands;

// Command pattern: a concrete command. Gives a user a new package at once.
// Receiver: SubscriptionService, which knows the packages (Strategy pattern) and saves the change.
//
// Unlike a user's own request, this is not scheduled for the next day and does not count
// as the user's one package change for today. Photos and upload history are not touched.
public class ChangePackageCommand : IAdminCommand
{
    private readonly string _userId;
    private readonly string _package;
    private readonly SubscriptionService _subscriptionService;

    public ChangePackageCommand(string userId, string package, SubscriptionService subscriptionService)
    {
        _userId = userId;
        _package = package;
        _subscriptionService = subscriptionService;
    }

    public async Task<AdminCommandResult> ExecuteAsync()
    {
        if (!_subscriptionService.IsValidPackage(_package))
        {
            return AdminCommandResult.Failed(StatusCodes.Status400BadRequest, "Unknown package.");
        }

        var userFound = await _subscriptionService.SetPackageNowAsync(_userId, _package);

        return userFound
            ? AdminCommandResult.Success()
            : AdminCommandResult.Failed(StatusCodes.Status404NotFound, "User not found.");
    }
}

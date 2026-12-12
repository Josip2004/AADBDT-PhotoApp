using PhotoApp.Api.Subscription;

namespace PhotoApp.Api.Admin.Commands;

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

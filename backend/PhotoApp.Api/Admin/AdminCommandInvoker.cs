namespace PhotoApp.Api.Admin;

public class AdminCommandInvoker
{
    private readonly ILogger<AdminCommandInvoker> _logger;

    public AdminCommandInvoker(ILogger<AdminCommandInvoker> logger)
    {
        _logger = logger;
    }

    public async Task<AdminCommandResult> ExecuteAsync(IAdminCommand command)
    {
        try
        {
            return await command.ExecuteAsync();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Administrative command {Command} failed.", command.GetType().Name);
            return AdminCommandResult.Failed(StatusCodes.Status500InternalServerError, "The change could not be saved. Please try again.");
        }
    }
}

namespace PhotoApp.Api.Admin;

// Command pattern: the Invoker.
// Runs any administrative command the same way, without knowing which command it is.
// Unexpected errors are logged here once, and the administrator gets a safe message
// instead of a stack trace or an SQL error.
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

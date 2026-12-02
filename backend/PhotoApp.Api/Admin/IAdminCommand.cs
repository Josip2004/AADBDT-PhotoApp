namespace PhotoApp.Api.Admin;

// Command pattern: the Command interface.
// One administrative change, packed into an object with everything it needs.
// It is created first (by AdminCommandFactory) and run later (by AdminCommandInvoker).
public interface IAdminCommand
{
    // Expected problems, like a missing user or invalid input, are returned as a failed result.
    // Only unexpected failures, like a lost database connection, are thrown.
    Task<AdminCommandResult> ExecuteAsync();
}

// The outcome of a command. Error is a short message that is safe to show to the administrator.
public class AdminCommandResult
{
    public int StatusCode { get; private init; }

    public string? Error { get; private init; }

    public bool Succeeded => Error is null;

    public static AdminCommandResult Success()
    {
        return new AdminCommandResult { StatusCode = StatusCodes.Status200OK };
    }

    public static AdminCommandResult Failed(int statusCode, string error)
    {
        return new AdminCommandResult { StatusCode = statusCode, Error = error };
    }
}

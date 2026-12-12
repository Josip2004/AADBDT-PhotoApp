namespace PhotoApp.Api.Admin;

public interface IAdminCommand
{
    Task<AdminCommandResult> ExecuteAsync();
}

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

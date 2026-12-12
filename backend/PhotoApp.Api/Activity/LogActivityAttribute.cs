namespace PhotoApp.Api.Activity;

[AttributeUsage(AttributeTargets.Method)]
public class LogActivityAttribute : Attribute
{
    public LogActivityAttribute(string action, string? targetType = null)
    {
        Action = action;
        TargetType = targetType;
    }

    public string Action { get; }

    public string? TargetType { get; }
}

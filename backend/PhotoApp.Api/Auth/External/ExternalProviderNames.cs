namespace PhotoApp.Api.Auth;

public static class ExternalProviderNames
{
    public const string Google = "Google";
    public const string GitHub = "GitHub";

    public static readonly IReadOnlyList<string> All = [Google, GitHub];
}

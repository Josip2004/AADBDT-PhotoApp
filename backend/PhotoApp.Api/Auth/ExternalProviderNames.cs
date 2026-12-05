namespace PhotoApp.Api.Auth;

// The only external sign-in providers the application knows. Each name is also the
// authentication scheme name and the LoginProvider value saved in AspNetUserLogins.
public static class ExternalProviderNames
{
    public const string Google = "Google";
    public const string GitHub = "GitHub";

    public static readonly IReadOnlyList<string> All = [Google, GitHub];
}

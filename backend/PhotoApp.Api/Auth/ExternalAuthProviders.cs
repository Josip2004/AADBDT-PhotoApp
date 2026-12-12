namespace PhotoApp.Api.Auth;

public class ExternalAuthProviders
{
    public ExternalAuthProviders(IReadOnlyList<string> enabled, IReadOnlyList<string> startupMessages, string frontendOrigin)
    {
        Enabled = enabled;
        StartupMessages = startupMessages;
        FrontendOrigin = frontendOrigin;
    }

    public IReadOnlyList<string> Enabled { get; }

    public IReadOnlyList<string> StartupMessages { get; }

    public string FrontendOrigin { get; }

    public bool IsEnabled(string provider) => Enabled.Contains(provider);
}

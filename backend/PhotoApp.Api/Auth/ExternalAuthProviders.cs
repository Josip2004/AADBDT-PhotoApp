namespace PhotoApp.Api.Auth;

// The external providers that were actually registered at startup. A provider is only listed
// when external authentication is enabled and its configuration is complete and valid,
// so the frontend never shows a button for a provider that cannot work.
public class ExternalAuthProviders
{
    public ExternalAuthProviders(IReadOnlyList<string> enabled, IReadOnlyList<string> startupMessages, string frontendOrigin)
    {
        Enabled = enabled;
        StartupMessages = startupMessages;
        FrontendOrigin = frontendOrigin;
    }

    public IReadOnlyList<string> Enabled { get; }

    // Why providers were or were not enabled. Written to the log once at startup.
    // They contain only provider names and reasons, never client IDs or secrets.
    public IReadOnlyList<string> StartupMessages { get; }

    // The one React app origin (Frontend:Origin, checked at startup). Every external sign-in redirect goes there,
    // and the external POST endpoints accept only this Origin. It never comes from the browser.
    public string FrontendOrigin { get; }

    public bool IsEnabled(string provider) => Enabled.Contains(provider);
}

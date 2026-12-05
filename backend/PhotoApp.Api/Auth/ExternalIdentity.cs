namespace PhotoApp.Api.Auth;

// Adapter pattern: the common identity model. Google and GitHub describe their users in different
// ways; their adapters translate both into this one shape, which is all the rest of the application sees.
//   Provider     "Google" or "GitHub" (ExternalProviderNames)
//   ProviderKey  the provider's stable user ID: Google "sub", GitHub numeric "id". Never an email or a user name.
//   Email        the address the provider reports, or null when it gives none
//   EmailVerified true only when the provider itself says the address is verified
//   DisplayName  only for showing to the user; never used to decide anything
public sealed record ExternalIdentity(
    string Provider,
    string ProviderKey,
    string? Email,
    bool EmailVerified,
    string? DisplayName);

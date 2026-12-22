namespace Charter.Relay;

/// <summary>The relay's configuration, bound from the <c>Relay</c> section (environment: <c>Relay__Name</c>).</summary>
public sealed class RelayOptions
{
    /// <summary>The configuration section name.</summary>
    public const string Section = "Relay";

    /// <summary>
    /// The origin browsers reach the relay at, for example <c>https://charter.example.com</c>. Required. It
    /// is the only origin a state-changing request may come from, and public URLs are built from it.
    /// </summary>
    public string PublicOrigin { get; set; } = "";

    /// <summary>Where the relay keeps its small state file and its cookie-signing keys.</summary>
    public string DataDir { get; set; } = "/data";

    /// <summary>The GitHub logins allowed to sign in. Anyone else is refused after authenticating.</summary>
    public string[] AllowedLogins { get; set; } = [];

    /// <summary>The GitHub OAuth app's client id.</summary>
    public string GitHubClientId { get; set; } = "";

    /// <summary>The GitHub OAuth app's client secret.</summary>
    public string GitHubClientSecret { get; set; } = "";

    /// <summary>True when <paramref name="login"/> is on the allow-list (GitHub logins are case-insensitive).</summary>
    public bool IsAllowed(string? login) =>
        !string.IsNullOrEmpty(login)
        && AllowedLogins.Any(allowed => string.Equals(allowed, login, StringComparison.OrdinalIgnoreCase));
}

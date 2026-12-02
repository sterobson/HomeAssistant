namespace HomeAssistant.Shared.Energy;

/// <summary>
/// How a house's NetDaemon app is getting on with Axle, and the public key the website encrypts a new Axle token to
/// (owner, 2026-12-01: some owners can't reach their Home Assistant, so the token is entered on the website). The app
/// reports everything but <see cref="PendingToken"/>, which the Functions app works out. Linked into the Functions app.
/// </summary>
public class AxleStatusDto
{
    /// <summary>The app's RSA public key, base64 SubjectPublicKeyInfo, for RSA-OAEP with SHA-256. Only the app holds the private key.</summary>
    public string? PublicKey { get; set; }

    /// <summary>"none", "settings" (the app's config file) or "web" (set from the website).</summary>
    public string TokenSource { get; set; } = "none";

    /// <summary>The <see cref="AxleTokenDto.SetAt"/> of the website token the app has applied (or removed), ISO 8601 UTC.</summary>
    public string? TokenSetAt { get; set; }

    public string? LastPollAt { get; set; }

    public bool? LastPollOk { get; set; }

    public string? LastError { get; set; }

    public string? ReportedAt { get; set; }

    /// <summary>A token entered on the website that the app has not applied yet.</summary>
    public bool PendingToken { get; set; }

    /// <summary>
    /// Where the app's push send key came from: "web" (fetched from the Functions app, encrypted to <see cref="PublicKey"/>),
    /// "settings" (<c>Push:SendKey</c> in the app's config file) or "none". Null from an app that predates it. Never the key.
    /// It rides on this status because the app already reports it and the status page already reads it.
    /// </summary>
    public string? PushKeySource { get; set; }
}

/// <summary>An Axle token entered on the website, encrypted to the app's public key. Empty means "remove it".</summary>
public class AxleTokenDto
{
    public string EncryptedToken { get; set; } = string.Empty;

    /// <summary>When it was entered, ISO 8601 UTC. Set by the Functions app.</summary>
    public string? SetAt { get; set; }
}

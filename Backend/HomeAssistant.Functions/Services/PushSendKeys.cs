using System.Security.Cryptography;
using System.Text;

namespace HomeAssistant.Functions.Services;

/// <summary>How a request's send key compares with what the house's key should be.</summary>
public enum PushSendKeyCheck
{
    /// <summary>The master <c>PushSendKey</c> setting is empty: nothing can be sent (fails closed).</summary>
    NotConfigured,

    /// <summary>The key is missing or is not this house's key (including the master key itself and another house's key).</summary>
    Refused,

    Accepted
}

/// <summary>
/// Each house has its own push send key (owner, 2026-12-02): <c>HMAC-SHA256(PushSendKey, "push-send:" + houseId)</c>,
/// base64. <c>PushSendKey</c> stays the master secret that only the Functions app holds. A key for one house is no good for
/// another, and the master is never sent anywhere. The key is delivered to the house's app encrypted to the public key that
/// app reported (<see cref="EncryptFor"/>), the way the Axle token travels in the other direction. Anyone who has a house ID
/// can still register a public key and so obtain that house's key: this limits one house's key to that house, it does not
/// make the house ID any less of a credential.
/// </summary>
public static class PushSendKeys
{
    private const string Purpose = "push-send:";

    /// <summary>The house's send key. The master is trimmed, as everywhere it is read; the house ID is used exactly as the request gave it.</summary>
    public static string Derive(string master, string houseId)
    {
        byte[] hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(master.Trim()), Encoding.UTF8.GetBytes(Purpose + houseId));
        return Convert.ToBase64String(hash);
    }

    /// <summary>
    /// Compares what the caller supplied with the house's key. Both sides are hashed first, so the comparison takes the same
    /// time whatever the lengths and however much of the key is right. Nothing here logs a key.
    /// </summary>
    public static PushSendKeyCheck Check(string? master, string houseId, string? supplied)
    {
        if (string.IsNullOrWhiteSpace(master))
        {
            return PushSendKeyCheck.NotConfigured;
        }

        if (string.IsNullOrWhiteSpace(supplied))
        {
            return PushSendKeyCheck.Refused;
        }

        byte[] expected = SHA256.HashData(Encoding.UTF8.GetBytes(Derive(master, houseId)));
        byte[] actual = SHA256.HashData(Encoding.UTF8.GetBytes(supplied.Trim()));
        return CryptographicOperations.FixedTimeEquals(expected, actual) ? PushSendKeyCheck.Accepted : PushSendKeyCheck.Refused;
    }

    /// <summary>
    /// Whether a status report that carries <paramref name="reported"/> as the app's public key, where <paramref name="previous"/>
    /// was stored, should tell the house's app to fetch its push key: only when the key is new or changed.
    /// </summary>
    public static bool ShouldAnnounce(string? previous, string? reported) =>
        !string.IsNullOrEmpty(reported) && !string.Equals(previous, reported, StringComparison.Ordinal);

    /// <summary>
    /// The house's key encrypted to the app's public key (base64 SubjectPublicKeyInfo; RSA-OAEP with SHA-256), as base64.
    /// Null when the key is not a usable public key: anyone with the house ID can post a status, so a bad one must never become an error.
    /// </summary>
    public static string? EncryptFor(string? publicKeyBase64, string key)
    {
        // A 4096-bit key is ~740 characters; anything much bigger is not one of ours and is not worth importing.
        if (string.IsNullOrWhiteSpace(publicKeyBase64) || publicKeyBase64.Length > 2048)
        {
            return null;
        }

        try
        {
            using RSA rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyBase64), out _);
            return Convert.ToBase64String(rsa.Encrypt(Encoding.UTF8.GetBytes(key), RSAEncryptionPadding.OaepSHA256));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            return null;
        }
    }
}

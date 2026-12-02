using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace HomeAssistant.Services;

/// <summary>Decrypts what the Functions app encrypted to this app's public key (RSA-OAEP, SHA-256).</summary>
public interface IAppDecryptor
{
    /// <summary>The app's public key, base64 SubjectPublicKeyInfo: what the app reports in <c>axle-status</c> for the website and the Functions app to encrypt to.</summary>
    string PublicKey { get; }

    /// <summary>The plain text of <paramref name="base64Ciphertext"/>, or null if it is not valid base64 or was not encrypted to this app's key.</summary>
    string? TryDecrypt(string base64Ciphertext);
}

/// <summary>
/// The app's one RSA-4096 key pair, shared by everything the website or the Functions app sends it in secret: the Axle token
/// and the push send key. It lives in the <c>PrivateKey</c> field of <c>axle.json</c> in the local cache folder (on the add-on,
/// <c>/data/HomeAssistant</c>, which survives restarts and updates), the file and field the Axle token store has always used,
/// so a key made before this class existed is still the key. If the field is missing or unreadable a new key is made and the
/// file replaced by one holding only it (a token or push key encrypted to the old key can no longer be read and must be sent
/// again; the Functions app does that for the push key when the new public key is reported).
/// There must be exactly one of these per app: two would each make a key if neither found one.
/// </summary>
public sealed class AppKeyPair : IAppDecryptor
{
    private const string FileName = "axle.json";
    private const string PrivateKeyProperty = "PrivateKey";

    private readonly RSA _rsa;

    public AppKeyPair(ILogger<AppKeyPair> logger)
        : this(logger, Path.Combine(LocalStorageFolder.Resolve(), FileName))
    {
    }

    /// <summary>For tests: <paramref name="path"/> null keeps nothing on disk.</summary>
    internal AppKeyPair(ILogger logger, string? path)
    {
        _rsa = RSA.Create();
        string? stored = ReadPrivateKey(path, logger);
        if (stored != null)
        {
            try
            {
                _rsa.ImportPkcs8PrivateKey(Convert.FromBase64String(stored), out _);
                PrivateKeyBase64 = stored;
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                logger.LogWarning(ex, "The app's key in {Path} could not be read; making a new one (a token set from the website must be entered again)", path);
            }
        }

        if (PrivateKeyBase64 == null)
        {
            _rsa.Dispose();
            // 4096 bits: RSA-OAEP with SHA-256 then carries up to 446 bytes, room for a long token (2048 bits takes only
            // 190, and Axle's token format is not documented).
            _rsa = RSA.Create(4096);
            PrivateKeyBase64 = Convert.ToBase64String(_rsa.ExportPkcs8PrivateKey());
            WriteNew(path, PrivateKeyBase64, logger);
        }

        PublicKey = Convert.ToBase64String(_rsa.ExportSubjectPublicKeyInfo());
    }

    public string PublicKey { get; }

    /// <summary>The private key, PKCS#8 base64, for the Axle token store to write back into <c>axle.json</c> with its token. Nothing else may read it.</summary>
    internal string PrivateKeyBase64 { get; }

    public string? TryDecrypt(string base64Ciphertext)
    {
        try
        {
            return Encoding.UTF8.GetString(_rsa.Decrypt(Convert.FromBase64String(base64Ciphertext), RSAEncryptionPadding.OaepSHA256));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }

    private static string? ReadPrivateKey(string? path, ILogger logger)
    {
        if (path == null || !File.Exists(path))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is JsonObject root)
            {
                foreach (System.Collections.Generic.KeyValuePair<string, JsonNode?> property in root)
                {
                    if (string.Equals(property.Key, PrivateKeyProperty, StringComparison.OrdinalIgnoreCase))
                    {
                        return property.Value?.GetValue<string>();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read {Path}", path);
        }

        return null;
    }

    private static void WriteNew(string? path, string privateKey, ILogger logger)
    {
        if (path == null)
        {
            return;
        }

        try
        {
            JsonObject root = new() { [PrivateKeyProperty] = privateKey };
            File.WriteAllText(path, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not write {Path}", path);
        }
    }
}

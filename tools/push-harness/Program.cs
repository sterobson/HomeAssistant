using HomeAssistant.Functions.Services;
using HomeAssistant.Shared.Notifications;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// A stand-in push service. It plays both halves of Web Push that a real browser and push service would: it holds the
// "browser" key pair and auth secret, receives what PushSender POSTs, checks the VAPID JWT, and decrypts the aes128gcm
// payload exactly as RFC 8291 says. If the real PushSender's output decrypts to the expected JSON, the encryption and
// VAPID signing are right. Throwaway keys, local only.

static string B64(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

static byte[] FromB64(string text)
{
    string s = text.Replace('-', '+').Replace('_', '/');
    return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
}

static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

static byte[] PublicPoint(ECParameters p) => Concat([0x04], p.Q.X!, p.Q.Y!);

// VAPID key pair (application server)
using ECDsa vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
ECParameters vapidParams = vapid.ExportParameters(true);
string vapidPublic = B64(PublicPoint(vapidParams));
string vapidPrivate = B64(vapidParams.D!);
Environment.SetEnvironmentVariable("VapidPublicKey", vapidPublic);
Environment.SetEnvironmentVariable("VapidPrivateKey", vapidPrivate);
Environment.SetEnvironmentVariable("VapidSubject", "mailto:test@example.invalid");

// The browser's subscription keys
using ECDiffieHellman ua = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
ECParameters uaParams = ua.ExportParameters(true);
byte[] uaPublic = PublicPoint(uaParams);
byte[] authSecret = RandomNumberGenerator.GetBytes(16);

int status = 201;
List<(string Path, Dictionary<string, string> Headers, byte[] Body)> received = [];
string prefix = "http://localhost:18733/";
using HttpListener listener = new();
listener.Prefixes.Add(prefix);
listener.Start();
_ = Task.Run(async () =>
{
    while (listener.IsListening)
    {
        HttpListenerContext context;
        try { context = await listener.GetContextAsync(); } catch { return; }
        using MemoryStream body = new();
        await context.Request.InputStream.CopyToAsync(body);
        Dictionary<string, string> headers = context.Request.Headers.AllKeys.ToDictionary(k => k!, k => context.Request.Headers[k!]!, StringComparer.OrdinalIgnoreCase);
        received.Add((context.Request.Url!.AbsolutePath, headers, body.ToArray()));
        context.Response.StatusCode = status;
        context.Response.Close();
    }
});

int failures = 0;
void Check(string what, bool ok, string? detail = null)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}{(detail != null && !ok ? "  -> " + detail : string.Empty)}");
    if (!ok) failures++;
}

using ILoggerFactory logs = LoggerFactory.Create(b => b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning));
PushSender sender = new(logs.CreateLogger<PushSender>());
Check("sender is configured from the three settings", sender.IsConfigured && sender.PublicKey == vapidPublic);

PushSubscriptionRecord record = new()
{
    PartitionKey = "house",
    RowKey = Guid.NewGuid().ToString("D"),
    Endpoint = prefix + "push/device-1",
    P256dh = B64(uaPublic),
    Auth = B64(authSecret)
};

PushSendRequestDto request = new()
{
    Type = NotificationTypes.InverterIgnoringCommands,
    Title = "Inverter ignoring the battery",
    Body = "The inverter is ignoring the battery. It reverted Force charge within 30 seconds. Unlock it in Home Assistant or the SolaX app. £ ✓",
    Url = "/battery",
    Tag = "inverterIgnoringCommands",
    TtlSeconds = 7200,
    Urgency = "high"
};

PushDeliveryResult result = await sender.SendAsync(record, request, CancellationToken.None);
Check("a 201 from the push service is Sent", result == PushDeliveryResult.Sent, result.ToString());

(string Path, Dictionary<string, string> Headers, byte[] Body) message = received.Last();
Check("posted to the subscription's own path", message.Path == "/push/device-1");
Check("Content-Encoding is aes128gcm", message.Headers.GetValueOrDefault("Content-Encoding") == "aes128gcm", message.Headers.GetValueOrDefault("Content-Encoding"));
Check("TTL is the requested 7200", message.Headers.GetValueOrDefault("TTL") == "7200", message.Headers.GetValueOrDefault("TTL"));
Check("Urgency is high", message.Headers.GetValueOrDefault("Urgency") == "high", message.Headers.GetValueOrDefault("Urgency"));
Check("Topic is the tag", message.Headers.GetValueOrDefault("Topic") == "inverterIgnoringCommands", message.Headers.GetValueOrDefault("Topic"));

// VAPID: Authorization: vapid t=<jwt>, k=<public key>   (RFC 8292)
string authorization = message.Headers.GetValueOrDefault("Authorization") ?? string.Empty;
Check("Authorization uses the vapid scheme with the public key", authorization.StartsWith("vapid t=") && authorization.Contains("k=" + vapidPublic), authorization);
string jwt = authorization.Split("t=")[1].Split(',')[0];
string[] parts = jwt.Split('.');
byte[] signature = FromB64(parts[2]);
bool signed = vapid.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), signature, HashAlgorithmName.SHA256);
Check("the VAPID JWT is signed by the VAPID private key (ES256)", signed);
using JsonDocument claims = JsonDocument.Parse(FromB64(parts[1]));
// The library names the origin as scheme and host only (no port); real push services are all on 443, where that is exact.
Check("JWT audience is the push service host", claims.RootElement.GetProperty("aud").GetString() == "http://localhost", claims.RootElement.GetProperty("aud").GetString());
Check("JWT subject is the configured contact", claims.RootElement.GetProperty("sub").GetString() == "mailto:test@example.invalid");
long exp = claims.RootElement.GetProperty("exp").GetInt64();
Check("JWT expires within 24 hours", exp > DateTimeOffset.UtcNow.ToUnixTimeSeconds() && exp <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 86400 + 60);

// RFC 8188 + 8291: decrypt as the browser would.
byte[] body = message.Body;
byte[] salt = body[..16];
uint recordSize = (uint)((body[16] << 24) | (body[17] << 16) | (body[18] << 8) | body[19]);
int keyIdLength = body[20];
byte[] asPublic = body[21..(21 + keyIdLength)];
byte[] cipher = body[(21 + keyIdLength)..];
ECParameters asParams = new() { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = asPublic[1..33], Y = asPublic[33..65] } };
using ECDiffieHellman asKey = ECDiffieHellman.Create(asParams);
byte[] shared = ua.DeriveRawSecretAgreement(asKey.PublicKey);
byte[] prkKey = HKDF.Extract(HashAlgorithmName.SHA256, shared, authSecret);
byte[] keyInfo = Concat(Encoding.ASCII.GetBytes("WebPush: info\0"), uaPublic, asPublic);
byte[] ikm = HKDF.Expand(HashAlgorithmName.SHA256, prkKey, 32, keyInfo);
byte[] prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
byte[] cek = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"));
byte[] nonce = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));
byte[] plain = new byte[cipher.Length - 16];
using AesGcm aes = new(cek, 16);
aes.Decrypt(nonce, cipher[..^16], cipher[^16..], plain);
int delimiter = Array.FindLastIndex(plain, b => b != 0);
Check("the last record ends with the 0x02 delimiter", plain[delimiter] == 0x02);
string json = Encoding.UTF8.GetString(plain[..delimiter]);
using JsonDocument payload = JsonDocument.Parse(json);
JsonElement root = payload.RootElement;
Check("payload title", root.GetProperty("title").GetString() == request.Title);
Check("payload body survives encryption, £ and ✓ included", root.GetProperty("body").GetString() == request.Body);
Check("payload tag, url and type", root.GetProperty("tag").GetString() == "inverterIgnoringCommands" && root.GetProperty("url").GetString() == "/battery"
    && root.GetProperty("type").GetString() == NotificationTypes.InverterIgnoringCommands);
Console.WriteLine("      decrypted payload: " + json);
Check("record size is the RFC default or larger", recordSize >= 4096, recordSize.ToString());

// What the push service says back
foreach ((int code, PushDeliveryResult expected) in new[] { (404, PushDeliveryResult.Gone), (410, PushDeliveryResult.Gone), (500, PushDeliveryResult.Failed), (403, PushDeliveryResult.Failed), (201, PushDeliveryResult.Sent) })
{
    status = code;
    PushDeliveryResult r = await sender.SendAsync(record, request, CancellationToken.None);
    Check($"push service answers {code} -> {expected}", r == expected, r.ToString());
}

// A tag that cannot be a topic is left out rather than failing the send
status = 201;
PushSendRequestDto longTag = new() { Type = request.Type, Title = request.Title, Body = request.Body, Url = request.Url, Tag = "vppAnnounced:ep:inverter@202612022340" };
await sender.SendAsync(record, longTag, CancellationToken.None);
Check("a long tag (not a valid topic) sends without a Topic header", !received.Last().Headers.ContainsKey("Topic"));

listener.Stop();
Console.WriteLine(failures == 0 ? "\nALL PASSED" : $"\n{failures} FAILED");
return failures == 0 ? 0 : 1;


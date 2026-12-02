# Push harness

Proves the Functions app's real `PushSender` produces valid Web Push, without a browser, a push service or Azure
(added 2026-12-02). It compiles `PushSender.cs` from the Functions project, plays the browser (a throwaway P-256 key pair and
auth secret) and the push service (a local `HttpListener`), then checks what arrives: the VAPID JWT's ES256 signature,
audience and expiry, the `TTL`/`Urgency`/`Topic` headers, and that the `aes128gcm` body decrypts (RFC 8188 and 8291, done by
hand here) to the expected `{ title, body, tag, url, type }`; and that 404/410 map to "gone" and 403/500 to "failed". All keys
are generated on each run and never printed.

```powershell
dotnet run --project tools/push-harness
```

Run it after upgrading `Lib.Net.Http.WebPush` or changing `PushSender`. It cannot prove delivery through Apple's, Google's or
Mozilla's push services; only the Send test notification button on a real device does.

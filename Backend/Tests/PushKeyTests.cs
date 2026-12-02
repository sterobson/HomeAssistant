using HomeAssistant.Functions.Services;
using HomeAssistant.Services;
using HomeAssistant.Services.Energy.Vpp;
using HomeAssistant.Services.Notifications;
using HomeAssistant.Shared;
using HomeAssistant.Shared.Energy;
using HomeAssistant.Shared.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reactive.Concurrency;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistant.Tests;

/// <summary>
/// Each house's own push send key (owner, 2026-12-02): how the Functions app derives and checks it
/// (<see cref="PushSendKeys"/>), that what it encrypts the NetDaemon app can decrypt, and how the app keeps, prefers, fetches
/// and reports it. The Functions endpoints themselves (<c>push-send</c>, <c>push-key</c>) are thin wrappers over those rules.
/// </summary>
[TestClass]
public sealed class PushKeyTests
{
    private const string Master = "a-long-random-master-secret";

    // One 4096-bit key pair for the tests that need one: making one takes a few seconds.
    private static readonly Lazy<AppKeyPair> SharedKeys = new(() => new AppKeyPair(Substitute.For<ILogger>(), null));

    // ---- The Functions app: derivation and checking ----

    [TestMethod]
    public void TheHouseKey_IsHmacSha256OfTheMasterAndThePurposeAndHouse_AsBase64()
    {
        byte[] expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(Master), Encoding.UTF8.GetBytes("push-send:1234567"));

        PushSendKeys.Derive(Master, "1234567").ShouldBe(Convert.ToBase64String(expected));
        PushSendKeys.Derive("  " + Master + "\n", "1234567").ShouldBe(Convert.ToBase64String(expected), "the master is trimmed, as everywhere it is read");
    }

    [TestMethod]
    public void TheHouseKey_DiffersByHouseAndByMaster_AndIsNotTheMaster()
    {
        string one = PushSendKeys.Derive(Master, "1111111");

        one.ShouldNotBe(PushSendKeys.Derive(Master, "2222222"));
        one.ShouldNotBe(PushSendKeys.Derive("another-master", "1111111"));
        one.ShouldNotBe(Master);
        one.ShouldBe(PushSendKeys.Derive(Master, "1111111"));
    }

    [TestMethod]
    public void PushSend_AcceptsTheRightHouseKey()
    {
        PushSendKeys.Check(Master, "1111111", PushSendKeys.Derive(Master, "1111111")).ShouldBe(PushSendKeyCheck.Accepted);
        PushSendKeys.Check(Master + " ", "1111111", " " + PushSendKeys.Derive(Master, "1111111") + " ").ShouldBe(PushSendKeyCheck.Accepted);
    }

    [TestMethod]
    public void PushSend_RefusesAnotherHousesKey_TheMasterKey_AndAMissingOne()
    {
        PushSendKeys.Check(Master, "1111111", PushSendKeys.Derive(Master, "2222222")).ShouldBe(PushSendKeyCheck.Refused);
        PushSendKeys.Check(Master, "1111111", Master).ShouldBe(PushSendKeyCheck.Refused, "the old global key no longer authorises sending");
        PushSendKeys.Check(Master, "1111111", "").ShouldBe(PushSendKeyCheck.Refused);
        PushSendKeys.Check(Master, "1111111", null).ShouldBe(PushSendKeyCheck.Refused);
        PushSendKeys.Check(Master, "1111111", "nonsense").ShouldBe(PushSendKeyCheck.Refused);
    }

    [TestMethod]
    public void PushSend_WithNoMasterSecret_FailsClosed_EvenForAnEmptyKey()
    {
        PushSendKeys.Check(null, "1111111", "").ShouldBe(PushSendKeyCheck.NotConfigured);
        PushSendKeys.Check("  ", "1111111", "anything").ShouldBe(PushSendKeyCheck.NotConfigured);
        PushSendKeys.Check("", "1111111", PushSendKeys.Derive("", "1111111")).ShouldBe(PushSendKeyCheck.NotConfigured);
    }

    [TestMethod]
    public void TheFunctionsApp_AnnouncesAKeyOnlyWhenTheAppsPublicKeyIsNewOrChanged_SoItCannotPingPong()
    {
        PushSendKeys.ShouldAnnounce(null, "key-a").ShouldBeTrue();
        PushSendKeys.ShouldAnnounce("", "key-a").ShouldBeTrue();
        PushSendKeys.ShouldAnnounce("key-a", "key-b").ShouldBeTrue();

        // The app reports after every poll and after every key it receives: none of those may announce again.
        PushSendKeys.ShouldAnnounce("key-a", "key-a").ShouldBeFalse();
        PushSendKeys.ShouldAnnounce("key-a", null).ShouldBeFalse();
        PushSendKeys.ShouldAnnounce("key-a", "").ShouldBeFalse();
        PushSendKeys.ShouldAnnounce(null, null).ShouldBeFalse();
    }

    // ---- push-key: what the Functions app encrypts, the app decrypts ----

    [TestMethod]
    public void TheKeyTheFunctionsAppEncrypts_IsTheKeyTheAppDecrypts()
    {
        AppKeyPair keys = SharedKeys.Value;
        string houseKey = PushSendKeys.Derive(Master, "1234567");

        string? encrypted = PushSendKeys.EncryptFor(keys.PublicKey, houseKey);

        encrypted.ShouldNotBeNull();
        encrypted.ShouldNotContain(houseKey);
        keys.TryDecrypt(encrypted).ShouldBe(houseKey);
    }

    [TestMethod]
    public void AKeyEncryptedForAnotherAppsPublicKey_IsQuietlyNotDecryptable()
    {
        AppKeyPair other = new(Substitute.For<ILogger>(), null);
        string encrypted = PushSendKeys.EncryptFor(other.PublicKey, "a-key")!;

        SharedKeys.Value.TryDecrypt(encrypted).ShouldBeNull();
        SharedKeys.Value.TryDecrypt("not base64 at all!").ShouldBeNull();
        SharedKeys.Value.TryDecrypt("").ShouldBeNull();
    }

    [TestMethod]
    public void AGarbageOrMissingPublicKey_GivesNothingToReturn_NotAnError()
    {
        // Anyone with the house ID can post an axle-status with any public key; push-key must answer 404 for it, not 500.
        PushSendKeys.EncryptFor(null, "a-key").ShouldBeNull();
        PushSendKeys.EncryptFor("", "a-key").ShouldBeNull();
        PushSendKeys.EncryptFor("not a key", "a-key").ShouldBeNull();
        PushSendKeys.EncryptFor(Convert.ToBase64String(new byte[] { 1, 2, 3 }), "a-key").ShouldBeNull();
        PushSendKeys.EncryptFor(new string('A', 100000), "a-key").ShouldBeNull();

        // A real but tiny key cannot carry a key under OAEP-SHA256.
        using RSA tiny = RSA.Create(1024);
        PushSendKeys.EncryptFor(Convert.ToBase64String(tiny.ExportSubjectPublicKeyInfo()), PushSendKeys.Derive(Master, "1")).ShouldNotBeNull();
        using RSA toosmall = RSA.Create(512);
        PushSendKeys.EncryptFor(Convert.ToBase64String(toosmall.ExportSubjectPublicKeyInfo()), PushSendKeys.Derive(Master, "1")).ShouldBeNull();
    }

    // ---- The shared key pair does not break axle.json ----

    [TestMethod]
    public void TheKeyPair_ReadsTheKeyTheAxleStoreAlreadyKept_AndTheStoreStillWritesItBack()
    {
        string path = Path.Combine(Path.GetTempPath(), $"push-key-test-{Guid.NewGuid():N}.json");
        try
        {
            AxleTokenStore store = new(new AxleConfiguration(), Substitute.For<ILogger<AxleTokenStore>>(), path);
            string publicKey = store.PublicKey;
            store.Apply(new AxleTokenDto { EncryptedToken = PushSendKeys.EncryptFor(publicKey, "the-token")!, SetAt = "2026-12-02T10:00:00Z" }, out _).ShouldBeTrue();

            // The file in the shape the Axle store has always written: PrivateKey, WebToken, WebTokenSetAt.
            using JsonDocument file = JsonDocument.Parse(File.ReadAllText(path));
            file.RootElement.TryGetProperty("PrivateKey", out _).ShouldBeTrue();
            file.RootElement.GetProperty("WebToken").GetString().ShouldBe("the-token");

            AppKeyPair keys = new(Substitute.For<ILogger>(), path);
            keys.PublicKey.ShouldBe(publicKey);
            new AxleTokenStore(new AxleConfiguration(), Substitute.For<ILogger<AxleTokenStore>>(), path).Token.ShouldBe("the-token");

            // And the one pair decrypts for the push key too.
            keys.TryDecrypt(PushSendKeys.EncryptFor(publicKey, "a-push-key")!).ShouldBe("a-push-key");
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---- The app: the settings override is preferred, and the key is kept ----

    private static PushKeyStore Store(string settingsKey, string? path = null) =>
        new(new PushConfiguration { SendKey = settingsKey }, Substitute.For<ILogger<PushKeyStore>>(), path);

    [TestMethod]
    public async Task TheSettingsOverride_IsPreferredOverTheKeyFromTheFunctionsApp()
    {
        PushKeyStore store = Store("  from-settings  ");
        await store.SetWebKeyAsync("from-web");

        store.Key.ShouldBe("from-settings");
        store.Source.ShouldBe("settings");
    }

    [TestMethod]
    public async Task WithoutAnOverride_TheKeyFromTheFunctionsAppIsUsed_AndWithNeitherThereIsNone()
    {
        PushKeyStore store = Store("");
        store.Key.ShouldBeNull();
        store.Source.ShouldBe("none");

        await store.SetWebKeyAsync("  from-web ");

        store.Key.ShouldBe("from-web");
        store.Source.ShouldBe("web");
    }

    [TestMethod]
    public async Task TheKeyFromTheFunctionsApp_SurvivesARestart_AndIsNotLogged()
    {
        string path = Path.Combine(Path.GetTempPath(), $"push-key-store-{Guid.NewGuid():N}.json");
        try
        {
            ILogger<PushKeyStore> logger = Substitute.For<ILogger<PushKeyStore>>();
            PushKeyStore store = new(new PushConfiguration(), logger, path);
            await store.SetWebKeyAsync("secret-house-key");

            new PushKeyStore(new PushConfiguration(), logger, path).Key.ShouldBe("secret-house-key");
            logger.ReceivedCalls().SelectMany(call => call.GetArguments()).Select(argument => argument?.ToString() ?? string.Empty)
                .ShouldNotContain(text => text.Contains("secret-house-key"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task TheStoreSaysWhenTheSourceChanges_ButNotForTheSameKeyAgain()
    {
        PushKeyStore store = Store("");
        int changes = 0;
        store.Changed += () =>
        {
            changes++;
            return Task.CompletedTask;
        };

        (await store.SetWebKeyAsync("k")).ShouldBeTrue();
        (await store.SetWebKeyAsync("k")).ShouldBeFalse();
        changes.ShouldBe(1);

        // A rotated key keeps the source ("web"), so the status needs no new report.
        (await store.SetWebKeyAsync("k2")).ShouldBeTrue();
        changes.ShouldBe(1);
    }

    // ---- The app: fetching ----

    private sealed class FakeSignalR : ISignalRConnectionService
    {
        private readonly Dictionary<string, Func<JsonElement, Task>> _handlers = new();

        public event Func<Task>? ConnectionRestored;

        public Task StartAsync() => Task.CompletedTask;

        public void On<T>(string methodName, Func<T, Task> handler)
        {
            if (handler is Func<JsonElement, Task> typed)
            {
                _handlers[methodName] = typed;
            }
        }

        public bool Handles(string methodName) => _handlers.ContainsKey(methodName);

        public Task Say(string methodName) => _handlers[methodName](JsonDocument.Parse("{}").RootElement);

        public Task RestoreConnection() => ConnectionRestored?.Invoke() ?? Task.CompletedTask;
    }

    private sealed class FakeApi(Func<string?> next) : IPushKeyApiClient
    {
        public int Calls { get; private set; }

        public Task<string?> GetEncryptedKeyAsync(string houseId)
        {
            Calls++;
            return Task.FromResult(next());
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static (PushKeyService Service, PushKeyStore Store, FakeApi Api, FakeSignalR SignalR, Clock Clock) CreateService(
        Func<string?> next, string settingsKey = "")
    {
        FakeApi api = new(next);
        FakeSignalR signalR = new();
        Clock clock = new();
        PushKeyStore store = Store(settingsKey);
        PushKeyService service = new(api, SharedKeys.Value, store, signalR, new WebSynchronisationConfiguration { HouseId = "1234567" },
            clock, Substitute.For<ILogger<PushKeyService>>(), Substitute.For<IGracefulShutdownService>());
        return (service, store, api, signalR, clock);
    }

    private static string EncryptedForTheApp(string key) => PushSendKeys.EncryptFor(SharedKeys.Value.PublicKey, key)!;

    [TestMethod]
    public async Task TheApp_FetchesTheKeyAtStartUp()
    {
        (PushKeyService service, PushKeyStore store, FakeApi api, FakeSignalR signalR, _) = CreateService(() => EncryptedForTheApp("key-1"));

        service.Start();
        await WaitUntilAsync(() => store.Key != null);

        store.Key.ShouldBe("key-1");
        store.Source.ShouldBe("web");
        api.Calls.ShouldBeGreaterThanOrEqualTo(1);
        signalR.Handles("push-key-changed").ShouldBeTrue();
    }

    [TestMethod]
    public async Task TheApp_FetchesTheKeyWhenTheFunctionsAppAnnouncesIt_AndWhenTheConnectionComesBack()
    {
        string? served = null;
        (PushKeyService service, PushKeyStore store, FakeApi api, FakeSignalR signalR, _) = CreateService(() => served);

        service.Start();
        await WaitUntilAsync(() => api.Calls >= 1);
        store.Key.ShouldBeNull("the Functions app had no public key from this app yet (404)");

        served = EncryptedForTheApp("key-after-event");
        await signalR.Say("push-key-changed");
        store.Key.ShouldBe("key-after-event");

        int callsBefore = api.Calls;
        served = EncryptedForTheApp("key-after-reconnect");
        await signalR.RestoreConnection();
        api.Calls.ShouldBe(callsBefore + 1);
        store.Key.ShouldBe("key-after-reconnect");
    }

    [TestMethod]
    public async Task AKeyForAnOlderPublicKey_IsQuietAndLeavesTheAppAsItWas()
    {
        string stale = PushSendKeys.EncryptFor(new AppKeyPair(Substitute.For<ILogger>(), null).PublicKey, "old")!;
        (PushKeyService service, PushKeyStore store, _, _, _) = CreateService(() => stale);

        await service.FetchAsync();
        await service.FetchAsync();

        store.Key.ShouldBeNull();
        store.Source.ShouldBe("none");
    }

    [TestMethod]
    public async Task AskingAgainIsRateLimited_SoAFailingSendDoesNotHammerTheFunctionsApp()
    {
        (PushKeyService service, _, FakeApi api, _, Clock clock) = CreateService(() => null);

        await service.RefreshAsync();
        await service.RefreshAsync();
        api.Calls.ShouldBe(1);

        clock.Now += PushKeyService.MinimumGap + TimeSpan.FromSeconds(1);
        await service.RefreshAsync();
        api.Calls.ShouldBe(2);
    }

    // ---- The client asks again when the key is missing or refused ----

    private sealed class StubHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public List<string> Keys { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Keys.Add(request.Headers.TryGetValues("X-Push-Send-Key", out IEnumerable<string>? values) ? values.Single() : string.Empty);
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    private sealed class CountingRefresher : IPushKeyRefresher
    {
        public int Asked { get; private set; }

        public Task RefreshAsync()
        {
            Asked++;
            return Task.CompletedTask;
        }
    }

    private static PushNotificationApiClient Client(StubHandler handler, PushKeyStore store, IPushKeyRefresher refresher) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("https://functions.example") }, store,
            Substitute.For<ILogger<PushNotificationApiClient>>(), refresher);

    [TestMethod]
    public async Task WithNoKey_ASendAsksForItAgain_AndSendsNothing()
    {
        StubHandler handler = new(HttpStatusCode.OK);
        CountingRefresher refresher = new();

        (await Client(handler, Store(""), refresher).SendAsync("1234567", new PushSendRequestDto())).ShouldBeFalse();

        handler.Keys.ShouldBeEmpty();
        refresher.Asked.ShouldBe(1);
    }

    private sealed class DeliveringRefresher(PushKeyStore store) : IPushKeyRefresher
    {
        public Task RefreshAsync() => store.SetWebKeyAsync("just-delivered");
    }

    [TestMethod]
    public async Task WithNoKey_AKeyThatArrivesWhileAsking_IsUsedForThatSameSend()
    {
        StubHandler handler = new(HttpStatusCode.OK);
        PushKeyStore store = Store("");

        (await Client(handler, store, new DeliveringRefresher(store)).SendAsync("1234567", new PushSendRequestDto())).ShouldBeTrue();

        handler.Keys.Single().ShouldBe("just-delivered");
    }

    [TestMethod]
    public async Task ARefusedDeliveredKey_IsFetchedAgain_ButARefusedOverrideIsNot()
    {
        CountingRefresher refresher = new();
        PushKeyStore delivered = Store("");
        await delivered.SetWebKeyAsync("rotated-away");

        (await Client(new StubHandler(HttpStatusCode.Unauthorized), delivered, refresher).SendAsync("1234567", new PushSendRequestDto())).ShouldBeFalse();
        refresher.Asked.ShouldBe(1);

        (await Client(new StubHandler(HttpStatusCode.Unauthorized), Store("old-global-key"), refresher).SendAsync("1234567", new PushSendRequestDto())).ShouldBeFalse();
        refresher.Asked.ShouldBe(1, "fetching cannot help while the override wins");
    }

    [TestMethod]
    public async Task TheClient_SendsTheDeliveredKeyInTheHeader()
    {
        StubHandler handler = new(HttpStatusCode.OK);
        PushKeyStore store = Store("");
        await store.SetWebKeyAsync("house-key");

        (await Client(handler, store, new CountingRefresher()).SendAsync("1234567", new PushSendRequestDto())).ShouldBeTrue();

        handler.Keys.Single().ShouldBe("house-key");
    }

    // ---- Status: whether the app has a key, and where from ----

    [TestMethod]
    public async Task TheAxleStatus_SaysWhereThePushKeyCameFrom_NeverTheKey()
    {
        IAxleClient axle = Substitute.For<IAxleClient>();
        IAxleTokenProvider tokens = Substitute.For<IAxleTokenProvider>();
        tokens.Source.Returns("none");
        tokens.PublicKey.Returns("public-key");
        IVppEventApiClient api = Substitute.For<IVppEventApiClient>();
        PushKeyStore pushKeys = Store("");
        VppEventService service = new(axle, tokens, null, api, new WebSynchronisationConfiguration { HouseId = "TEST" },
            Substitute.For<IScheduler>(), new Clock(), Substitute.For<ILogger<VppEventService>>(), Substitute.For<IGracefulShutdownService>(),
            null, pushKeys);

        await service.PollAsync();
        await api.Received(1).PostStatusAsync("TEST", Arg.Is<AxleStatusDto>(s => s.PushKeySource == "none"));

        await pushKeys.SetWebKeyAsync("secret-house-key");
        await service.PollAsync();
        await api.Received(1).PostStatusAsync("TEST", Arg.Is<AxleStatusDto>(s => s.PushKeySource == "web" && !JsonSerializer.Serialize(s).Contains("secret-house-key")));
    }

    // ---- The registrations resolve ----

    [TestMethod]
    public void TheRegistrations_Resolve_AndShareOneKeyPair_WithoutTouchingTheRealCacheFolder()
    {
        // EnergyApp takes PushKeyService in its constructor and VppEventService takes the Axle token store, so a registration
        // that could not be resolved would stop the battery controller starting. program.cs supplies the rest of what they need.
        string folder = Path.Combine(Path.GetTempPath(), $"push-key-di-{Guid.NewGuid():N}");
        string? before = Environment.GetEnvironmentVariable(LocalStorageFolder.OverrideVariable);
        Environment.SetEnvironmentVariable(LocalStorageFolder.OverrideVariable, folder);
        try
        {
            ServiceCollection services = new();
            services.AddLogging();
            services.AddSingleton(Substitute.For<ISignalRConnectionService>());
            services.AddSingleton(Substitute.For<IGracefulShutdownService>());
            services.AddSingleton<TimeProvider>(TimeProvider.System);
            services.AddSingleton(new WebSynchronisationConfiguration { HouseId = "TEST-HOUSE", ScheduleApiUrl = "http://localhost:1/" });
            services.AddSingleton(new AxleConfiguration());
            services.AddSingleton(new PushConfiguration());
            services.AddPushKeys();

            using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
            using IServiceScope scope = provider.CreateScope();

            PushKeyService service = scope.ServiceProvider.GetRequiredService<PushKeyService>();
            scope.ServiceProvider.GetRequiredService<IPushKeyRefresher>().ShouldBeSameAs(service);
            scope.ServiceProvider.GetRequiredService<IPushSendKeyProvider>().ShouldBeSameAs(scope.ServiceProvider.GetRequiredService<PushKeyStore>());
            scope.ServiceProvider.GetRequiredService<IPushNotificationApiClient>().ShouldBeOfType<PushNotificationApiClient>();
            scope.ServiceProvider.GetRequiredService<IPushKeyApiClient>().ShouldBeOfType<PushKeyApiClient>();

            // One pair: the Axle store and the push key decrypt for the same public key, and axle.json was made once, in the folder we chose.
            IAxleTokenProvider axle = scope.ServiceProvider.GetRequiredService<IAxleTokenProvider>();
            axle.PublicKey.ShouldBe(scope.ServiceProvider.GetRequiredService<IAppDecryptor>().PublicKey);
            File.Exists(Path.Combine(folder, "axle.json")).ShouldBeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable(LocalStorageFolder.OverrideVariable, before);
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(25);
        }
    }
}

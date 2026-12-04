using HomeAssistant.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NetDaemon.AppModel;
using NetDaemon.HassModel;
using NetDaemon.HassModel.Entities;
using NetDaemon.Runtime;
using NSubstitute;
using Shouldly;
using System.Reflection;
using System.Text.Json;

namespace HomeAssistant.Tests;

/// <summary>
/// 2026-12-03 17:35: the Supervisor restarted Home Assistant, NetDaemon unloaded every app and loaded fresh ones in the same process,
/// and the old instances' background loops, SignalR handlers and a self-re-arming timer carried on beside the new ones
/// (HOME-ASSISTANT.md gotcha 58). These tests pin that an unloaded instance stops: its token is cancelled, its SignalR handlers are taken
/// off, and nothing it sends reaches Home Assistant.
/// </summary>
[TestClass]
public class AppInstanceLifetimeTests
{
    private static GracefulShutdownService NewProcessWide() =>
        new(Substitute.For<IHostApplicationLifetime>(), NullLogger<GracefulShutdownService>.Instance);

    private static SignalRConnectionService NewConnection() =>
        new(NullLogger<SignalRConnectionService>.Instance, new WebSynchronisationConfiguration(), new HttpClient());

    // --- the instance's shutdown token ---

    [TestMethod]
    public void DisposingTheInstancesShutdownService_CancelsItsTokenAndLeavesTheProcessAlone()
    {
        GracefulShutdownService processWide = NewProcessWide();
        AppScopeShutdownService instance = new(processWide);
        CancellationToken token = instance.ShutdownToken;

        token.IsCancellationRequested.ShouldBeFalse();
        instance.Dispose();

        token.IsCancellationRequested.ShouldBeTrue("a background loop watching it must stop when the instance is unloaded");
        processWide.ShutdownToken.IsCancellationRequested.ShouldBeFalse("a reload is not a shutdown of the app");
        instance.ShutdownToken.IsCancellationRequested.ShouldBeTrue("and it can still be read afterwards, by a loop that is winding down");
    }

    [TestMethod]
    public async Task AProcessWideShutdown_CancelsEveryInstancesToken()
    {
        GracefulShutdownService processWide = NewProcessWide();
        AppScopeShutdownService first = new(processWide);
        AppScopeShutdownService second = new(processWide);

        // The grace period is ten seconds; only the cancellation, which comes first, matters here.
        _ = processWide.RequestShutdownAsync("test");
        await Task.Delay(50);

        first.ShutdownToken.IsCancellationRequested.ShouldBeTrue();
        second.ShutdownToken.IsCancellationRequested.ShouldBeTrue();
    }

    [TestMethod]
    public async Task ALoopThatWatchesTheInstancesToken_StopsWhenTheInstanceIsDisposed()
    {
        AppScopeShutdownService instance = new(NewProcessWide());
        int ticks = 0;
        Task loop = Task.Run(async () =>
        {
            CancellationToken token = instance.ShutdownToken;
            while (!token.IsCancellationRequested)
            {
                ticks++;
                try { await Task.Delay(10, token); }
                catch (TaskCanceledException) { break; }
            }
        });

        await Task.Delay(60);
        instance.Dispose();
        await loop.WaitAsync(TimeSpan.FromSeconds(2));

        ticks.ShouldBeGreaterThan(0);
        loop.IsCompletedSuccessfully.ShouldBeTrue();
    }

    // --- the instance's SignalR handlers ---

    [TestMethod]
    public void DisposingAnInstancesSignalRFacade_TakesOffItsHandlersOnly()
    {
        SignalRConnectionService connection = NewConnection();
        AppScopedSignalRConnection oldInstance = new(connection);
        AppScopedSignalRConnection newInstance = new(connection);

        oldInstance.On<JsonElement>("schedules-changed", _ => Task.CompletedTask);
        oldInstance.On<JsonElement>("device-settings-changed", _ => Task.CompletedTask);
        oldInstance.ConnectionRestored += () => Task.CompletedTask;
        newInstance.On<JsonElement>("schedules-changed", _ => Task.CompletedTask);
        newInstance.ConnectionRestored += () => Task.CompletedTask;
        connection.RegisteredHandlerCount.ShouldBe(3);
        connection.ConnectionRestoredHandlerCount.ShouldBe(2);

        oldInstance.Dispose();

        connection.RegisteredHandlerCount.ShouldBe(1, "the new instance's handler stays; the unloaded one's are gone");
        connection.ConnectionRestoredHandlerCount.ShouldBe(1);
    }

    [TestMethod]
    public void AFacadeThatIsDisposed_RegistersNothingMore()
    {
        SignalRConnectionService connection = NewConnection();
        AppScopedSignalRConnection instance = new(connection);
        instance.Dispose();

        instance.On<JsonElement>("late", _ => Task.CompletedTask);
        instance.ConnectionRestored += () => Task.CompletedTask;

        connection.RegisteredHandlerCount.ShouldBe(0);
        connection.ConnectionRestoredHandlerCount.ShouldBe(0);
    }

    [TestMethod]
    public void RemovingAHandlerTwice_IsHarmless()
    {
        SignalRConnectionService connection = NewConnection();
        IDisposable handler = connection.AddHandler<JsonElement>("x", _ => Task.CompletedTask);
        connection.AddHandler<JsonElement>("y", _ => Task.CompletedTask);

        handler.Dispose();
        handler.Dispose();

        connection.RegisteredHandlerCount.ShouldBe(1);
    }

    // --- the container really disposes a scope's services ---

    [TestMethod]
    public async Task ADisposedScope_StopsItsTokenAndTakesOffItsHandlers_WhileTheOtherScopeCarriesOn()
    {
        ServiceCollection services = new();
        services.AddSingleton(NewProcessWide());
        services.AddScoped<IGracefulShutdownService, AppScopeShutdownService>();
        SignalRConnectionService connection = NewConnection();
        services.AddSingleton(connection);
        services.AddScoped<ISignalRConnectionService, AppScopedSignalRConnection>();
        await using ServiceProvider provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        AsyncServiceScope oldScope = provider.CreateAsyncScope();
        AsyncServiceScope newScope = provider.CreateAsyncScope();
        CancellationToken oldToken = oldScope.ServiceProvider.GetRequiredService<IGracefulShutdownService>().ShutdownToken;
        CancellationToken newToken = newScope.ServiceProvider.GetRequiredService<IGracefulShutdownService>().ShutdownToken;
        oldScope.ServiceProvider.GetRequiredService<ISignalRConnectionService>().On<JsonElement>("a", _ => Task.CompletedTask);
        newScope.ServiceProvider.GetRequiredService<ISignalRConnectionService>().On<JsonElement>("a", _ => Task.CompletedTask);
        connection.RegisteredHandlerCount.ShouldBe(2);

        await oldScope.DisposeAsync();

        oldToken.IsCancellationRequested.ShouldBeTrue();
        newToken.IsCancellationRequested.ShouldBeFalse();
        connection.RegisteredHandlerCount.ShouldBe(1);
        await newScope.DisposeAsync();
    }

    // --- nothing an unloaded instance sends reaches Home Assistant ---

    [TestMethod]
    public async Task ADisposedContext_SendsNoCommand_ButALiveOneDoes()
    {
        List<ServiceCall> sent = [];
        ServiceCallRetrier retrier = new(call => { sent.Add(call); return Task.CompletedTask; }, _ => Task.CompletedTask,
            NullLogger.Instance);
        RetryingHaContext context = new(Substitute.For<IHaContext>(), retrier);

        context.CallService("switch", "turn_on", ServiceTarget.FromEntity("switch.x"));
        (await context.CallServiceConfirmedAsync("switch", "turn_on", ServiceTarget.FromEntity("switch.x"))).ShouldBeTrue();
        await Task.Delay(50);
        sent.Count.ShouldBe(2);

        await context.DisposeAsync();

        context.CallService("switch", "turn_off", ServiceTarget.FromEntity("switch.x"));
        (await context.CallServiceConfirmedAsync("switch", "turn_off", ServiceTarget.FromEntity("switch.x"))).ShouldBeFalse(
            "the boiler relay, the inverter and the 3D view send through this: an unloaded instance must not move them");
        await Task.Delay(50);
        sent.Count.ShouldBe(2, "nothing was sent after the context was disposed");
    }

    // --- NetDaemon itself ---

    [TestMethod]
    public async Task WhenNetDaemonUnloadsAnApp_ItsScopedServicesAreDisposed()
    {
        // The fix rests on this: NetDaemon unloads every app when Home Assistant's connection drops, and it must dispose the app's
        // scope for the per-instance token and SignalR facade to be disposed with it. Run against the real app model.
        LifetimeProbe.Disposed = 0;
        LifetimeProbe.Created = 0;

        IHost host = Host.CreateDefaultBuilder()
            .UseNetDaemonRuntime()
            .ConfigureServices(services =>
            {
                services.AddAppsFromAssembly(typeof(AppInstanceLifetimeTests).Assembly);
                services.AddScoped<LifetimeProbe>();
            })
            .Build();

        IAppModel appModel = host.Services.GetRequiredService<IAppModel>();
        IAppModelContext context = await appModel.LoadNewApplicationContext(CancellationToken.None);
        LifetimeProbe.Created.ShouldBe(1, "the probe app was loaded");
        LifetimeProbe.Disposed.ShouldBe(0);

        await context.DisposeAsync();

        LifetimeProbe.Disposed.ShouldBe(1, "unloading an app disposes its scope, and so every scoped service it used");
    }
}

/// <summary>A scoped service that says when the container disposed it.</summary>
internal sealed class LifetimeProbe : IDisposable
{
    public static int Created;
    public static int Disposed;

    public LifetimeProbe() => Interlocked.Increment(ref Created);

    public void Dispose() => Interlocked.Increment(ref Disposed);
}

[NetDaemonApp]
internal sealed class LifetimeProbeApp(LifetimeProbe probe)
{
    public LifetimeProbe Probe { get; } = probe;
}

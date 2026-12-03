using HomeAssistant.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using System.Net;
using System.Text;

namespace HomeAssistant.Tests;

/// <summary>
/// After a website update the app asks the Supervisor to restart its own add-on, once, and stops itself if that
/// cannot be done. These pin the decisions with fakes; that the Supervisor really restarts the add-on from inside
/// the container can only be seen on a real update.
/// </summary>
[TestClass]
public sealed class AddonRestartTests
{
    private sealed class FakeSupervisor(bool isAddOn, Exception? restartFails = null) : IAddonSupervisor
    {
        public int RestartCalls { get; private set; }

        public bool IsAddOn => isAddOn;

        public Task<AddonInfo?> GetInfoAsync(CancellationToken cancellationToken) => Task.FromResult<AddonInfo?>(null);

        public Task RestartAsync(CancellationToken cancellationToken)
        {
            RestartCalls++;
            return restartFails == null ? Task.CompletedTask : Task.FromException(restartFails);
        }
    }

    private static AddonRestarter Restarter(FakeSupervisor supervisor, List<TimeSpan>? delays = null) =>
        new(supervisor, NullLogger<AddonRestarter>.Instance, span =>
        {
            delays?.Add(span);
            return Task.CompletedTask;
        });

    [TestMethod]
    public async Task OutsideAnAddOn_NothingIsAskedOfTheSupervisor()
    {
        FakeSupervisor supervisor = new(isAddOn: false);

        (await Restarter(supervisor).RequestRestartAsync()).ShouldBe(AddonRestartOutcome.NotAnAddOn);

        supervisor.RestartCalls.ShouldBe(0, "a copy on a developer's machine must never restart the house's add-on");
    }

    [TestMethod]
    public async Task WhenTheSupervisorRefuses_TheCallerIsToldToStopTheApp()
    {
        FakeSupervisor supervisor = new(isAddOn: true, restartFails: new HttpRequestException("The Supervisor answered 403"));

        (await Restarter(supervisor).RequestRestartAsync()).ShouldBe(AddonRestartOutcome.RequestFailed);

        supervisor.RestartCalls.ShouldBe(1);
    }

    [TestMethod]
    public async Task WhenTheRequestTimesOut_TheCallerIsToldToStopTheApp()
    {
        FakeSupervisor supervisor = new(isAddOn: true, restartFails: new OperationCanceledException());

        (await Restarter(supervisor).RequestRestartAsync()).ShouldBe(AddonRestartOutcome.RequestFailed);
    }

    [TestMethod]
    public async Task WhenTheSupervisorAccepts_WaitsToBeStopped_ThenSaysItIsStillRunning()
    {
        FakeSupervisor supervisor = new(isAddOn: true);
        List<TimeSpan> delays = [];

        (await Restarter(supervisor, delays).RequestRestartAsync()).ShouldBe(AddonRestartOutcome.AcceptedButStillRunning);

        supervisor.RestartCalls.ShouldBe(1);
        delays.ShouldBe([AddonRestarter.StopWait], "it gives the Supervisor time to stop it before falling back");
    }

    [TestMethod]
    public async Task TheRestartIsRequestedOnlyOnce_WhateverHappenedTheFirstTime()
    {
        FakeSupervisor supervisor = new(isAddOn: true, restartFails: new HttpRequestException("no"));
        AddonRestarter restarter = Restarter(supervisor);

        await restarter.RequestRestartAsync();
        (await restarter.RequestRestartAsync()).ShouldBe(AddonRestartOutcome.AlreadyRequested);

        supervisor.RestartCalls.ShouldBe(1, "a restart that may have been delivered must never be sent twice");
    }

    [TestMethod]
    public void TheSupervisorsInfoAnswer_GivesWatchdogAndBoot()
    {
        AddonInfo? info = AddonSupervisor.ParseInfo("""{"result":"ok","data":{"slug":"c6a2317c_netdaemon6","watchdog":true,"boot":"auto","options":{"secret":"x"}}}""");

        info.ShouldBe(new AddonInfo("c6a2317c_netdaemon6", true, "auto"));
    }

    [TestMethod]
    public void AWatchdogTheSupervisorDoesNotSay_IsNullNotOff()
    {
        AddonSupervisor.ParseInfo("""{"result":"ok","data":{"slug":"x","boot":"manual"}}""").ShouldBe(new AddonInfo("x", null, "manual"));
        AddonSupervisor.ParseInfo("""{"result":"ok","data":{"watchdog":false}}""")!.Watchdog.ShouldBe(false);
        AddonSupervisor.ParseInfo("""{"result":"error","message":"no"}""").ShouldBeNull();
        AddonSupervisor.ParseInfo("not json").ShouldBeNull();
    }

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static AddonSupervisor Supervisor(StubHandler handler, string? token) =>
        new(new HttpClient(handler), NullLogger<AddonSupervisor>.Instance, name => name == "SUPERVISOR_TOKEN" ? token : null);

    [TestMethod]
    public async Task Restart_PostsToTheAddOnsOwnSelfPath_WithTheSupervisorToken()
    {
        StubHandler handler = new(HttpStatusCode.OK, """{"result":"ok","data":{}}""");

        await Supervisor(handler, "the-token").RestartAsync(CancellationToken.None);

        HttpRequestMessage request = handler.Requests.ShouldHaveSingleItem();
        request.Method.ShouldBe(HttpMethod.Post);
        request.RequestUri!.ToString().ShouldBe("http://supervisor/addons/self/restart", "never another add-on's slug");
        request.Headers.Authorization!.Scheme.ShouldBe("Bearer");
        request.Headers.Authorization.Parameter.ShouldBe("the-token");
    }

    [TestMethod]
    public async Task Restart_ThrowsWhenTheSupervisorAnswersAnError()
    {
        StubHandler handler = new(HttpStatusCode.OK, """{"result":"error","message":"Add-on is not running"}""");

        HttpRequestException error = await Should.ThrowAsync<HttpRequestException>(() => Supervisor(handler, "t").RestartAsync(CancellationToken.None));
        error.Message.ShouldContain("Add-on is not running");

        await Should.ThrowAsync<HttpRequestException>(() =>
            Supervisor(new StubHandler(HttpStatusCode.Forbidden, "{}"), "t").RestartAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task WithoutASupervisorToken_NothingIsSentAndNothingIsRead()
    {
        StubHandler handler = new(HttpStatusCode.OK, "{}");
        AddonSupervisor supervisor = Supervisor(handler, token: null);

        supervisor.IsAddOn.ShouldBeFalse();
        (await supervisor.GetInfoAsync(CancellationToken.None)).ShouldBeNull();
        await Should.ThrowAsync<InvalidOperationException>(() => supervisor.RestartAsync(CancellationToken.None));
        handler.Requests.ShouldBeEmpty();
    }

    [TestMethod]
    public void AnUpdateAppliedAnHourAgoOrLess_IsNotAppliedAgain()
    {
        string folder = Path.Combine(Path.GetTempPath(), "ha-update-attempt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            ManualTime time = new(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
            UpdateAttemptLog log = new(folder, time, NullLogger<UpdateAttemptLog>.Instance);

            log.WasRecentlyApplied("20261202120000", out _).ShouldBeFalse("nothing applied yet");

            log.RecordApplied("20261202120000");
            time.Advance(TimeSpan.FromMinutes(5));
            log.WasRecentlyApplied("20261202120000", out DateTimeOffset appliedAt).ShouldBeTrue("the same version, five minutes later, is a loop");
            appliedAt.ShouldBe(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
            log.WasRecentlyApplied("20261202130000", out _).ShouldBeFalse("a different version is a new update");

            time.Advance(UpdateAttemptLog.RefuseFor);
            log.WasRecentlyApplied("20261202120000", out _).ShouldBeFalse("after an hour the owner may ask again");
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [TestMethod]
    public async Task TheRunningStatusReport_CarriesTheWatchdog_OnlyWhenTheSupervisorSaysIt()
    {
        IAppUpdateApiClient api = Substitute.For<IAppUpdateApiClient>();
        IAddonSupervisor supervisor = Substitute.For<IAddonSupervisor>();
        supervisor.IsAddOn.Returns(true);
        supervisor.GetInfoAsync(Arg.Any<CancellationToken>()).Returns(new AddonInfo("slug", false, "auto"));

        await Service(api, supervisor).ReportRunningStatusAsync();

        await api.Received(1).ReportRunningVersionAsync("house", "20261202120000", Arg.Is<AddonInfo?>(a => a != null && a.Watchdog == false && a.Boot == "auto"), null);

        IAppUpdateApiClient plainApi = Substitute.For<IAppUpdateApiClient>();
        IAddonSupervisor notAnAddOn = Substitute.For<IAddonSupervisor>();
        notAnAddOn.IsAddOn.Returns(false);

        await Service(plainApi, notAnAddOn).ReportRunningStatusAsync();

        await plainApi.Received(1).ReportRunningVersionAsync("house", "20261202120000", null, null);
        await notAnAddOn.DidNotReceive().GetInfoAsync(Arg.Any<CancellationToken>());
    }

    private static AppUpdateService Service(IAppUpdateApiClient api, IAddonSupervisor supervisor)
    {
        AppUpdateService service = new(
            api,
            Substitute.For<IGracefulShutdownService>(),
            Substitute.For<ISignalRConnectionService>(),
            new WebSynchronisationConfiguration { HouseId = "house" },
            supervisor,
            Substitute.For<IAddonRestarter>(),
            Substitute.For<IUpdateAttemptLog>(),
            NullLogger<AppUpdateService>.Instance);
        service.SetCurrentVersionForTest("20261202120000");
        return service;
    }

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}

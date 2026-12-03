using HomeAssistant.Services;
using HomeAssistant.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace HomeAssistant.Tests;

/// <summary>
/// What makes a website update either work or say plainly why it did not (2026-12-03: a deploy that copied over the
/// running add-on's files left the app unable to act on the update signal, and nothing said so). These use fakes and a
/// temporary folder; none of them applies an update, which would swap the test host's own folder.
/// </summary>
[TestClass]
public sealed class AppUpdateReliabilityTests
{
    private const string Running = "20261203120000";
    private const string Newer = "20261203133914";

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    /// <summary>A logger that fails on every call, as the add-on's did once its files had been overwritten.</summary>
    private sealed class ThrowingLogger : ILogger<AppUpdateService>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => throw new BadImageFormatException("Index not found. (0x80131124)");
    }

    private static string TempFolder()
    {
        string folder = Path.Combine(Path.GetTempPath(), "ha-installed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static void WriteBuild(string folder, string version, string dllContent)
    {
        File.WriteAllText(Path.Combine(folder, InstalledFiles.VersionFileName), version);
        File.WriteAllText(Path.Combine(folder, InstalledFiles.AssemblyFileName), dllContent);
    }

    private static AppUpdateService Service(
        IAppUpdateApiClient api,
        ManualTime? time = null,
        IUpdateAttemptLog? attempts = null,
        ISignalRConnectionService? signalR = null,
        IGracefulShutdownService? shutdown = null,
        ILogger<AppUpdateService>? logger = null)
    {
        AppUpdateService service = new(
            api,
            shutdown ?? Substitute.For<IGracefulShutdownService>(),
            signalR ?? Substitute.For<ISignalRConnectionService>(),
            new WebSynchronisationConfiguration { HouseId = "house" },
            Substitute.For<IAddonSupervisor>(),
            Substitute.For<IAddonRestarter>(),
            attempts ?? Substitute.For<IUpdateAttemptLog>(),
            logger ?? NullLogger<AppUpdateService>.Instance,
            time);
        service.SetCurrentVersionForTest(Running);
        return service;
    }

    // ---- The files under a running process being replaced -------------------------------------------------------------

    [TestMethod]
    public void FilesThatAreAsTheyWere_AreNotReplaced()
    {
        string folder = TempFolder();
        try
        {
            WriteBuild(folder, Running, "one");
            InstallFingerprint atStart = InstalledFiles.Read(folder);

            InstalledFiles.ReplacedWith(atStart, InstalledFiles.Read(folder)).ShouldBeNull();
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [TestMethod]
    public void ACopyOverTheRunningBuild_IsReplacement_AndNamesTheVersionNowOnDisk()
    {
        string folder = TempFolder();
        try
        {
            WriteBuild(folder, Running, "one");
            InstallFingerprint atStart = InstalledFiles.Read(folder);

            WriteBuild(folder, Newer, "a longer second build");

            InstalledFiles.ReplacedWith(atStart, InstalledFiles.Read(folder)).ShouldBe(Newer);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [TestMethod]
    public void ABuildCopiedWithTheSameVersionStamp_IsStillReplacement()
    {
        string folder = TempFolder();
        try
        {
            WriteBuild(folder, Running, "one");
            InstallFingerprint atStart = InstalledFiles.Read(folder);

            // Same stamp, different assembly: the version file alone would never notice.
            File.WriteAllText(Path.Combine(folder, InstalledFiles.AssemblyFileName), "a different assembly");

            InstalledFiles.ReplacedWith(atStart, InstalledFiles.Read(folder)).ShouldBe(Running);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [TestMethod]
    public void AnAssemblyThatHasGone_IsReplacement_WithAnUnknownVersionIfNoneCanBeRead()
    {
        string folder = TempFolder();
        try
        {
            WriteBuild(folder, Running, "one");
            InstallFingerprint atStart = InstalledFiles.Read(folder);

            File.Delete(Path.Combine(folder, InstalledFiles.AssemblyFileName));
            File.Delete(Path.Combine(folder, InstalledFiles.VersionFileName));

            InstalledFiles.ReplacedWith(atStart, InstalledFiles.Read(folder)).ShouldBe(InstalledFiles.UnknownDiskVersion);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [TestMethod]
    public void AFolderThatDoesNotExist_ReadsAsNothing_WithoutThrowing()
    {
        InstalledFiles.Read(Path.Combine(Path.GetTempPath(), "ha-no-such-" + Guid.NewGuid().ToString("N")))
            .ShouldBe(new InstallFingerprint(null, null, null));
    }

    [TestMethod]
    public async Task WhenTheFilesAreReplaced_TheWebsiteIsToldOnce_AndToldAgainWhenTheyAreBackAsTheyWere()
    {
        string folder = TempFolder();
        try
        {
            WriteBuild(folder, Running, "one");
            DateTime originalWritten = InstalledFiles.Read(folder).AssemblyWrittenUtc!.Value;
            IAppUpdateApiClient api = Substitute.For<IAppUpdateApiClient>();
            AppUpdateService service = Service(api);
            service.SetInstallFolderForTest(folder);

            await service.CheckInstalledFilesAsync();
            await api.DidNotReceive().ReportRunningVersionAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<AddonInfo?>(), Arg.Any<string?>());

            WriteBuild(folder, Newer, "a longer second build");
            await service.CheckInstalledFilesAsync();
            await service.CheckInstalledFilesAsync();

            await api.Received(1).ReportRunningVersionAsync("house", Running, Arg.Any<AddonInfo?>(), Newer);
            service.FilesReplacedDiskVersion.ShouldBe(Newer);

            // The same files going back (a second copy of the old build) clears it, so the page does not keep a warning
            // for a process that is fine again.
            WriteBuild(folder, Running, "one");
            File.SetLastWriteTimeUtc(Path.Combine(folder, InstalledFiles.AssemblyFileName), originalWritten);
            await service.CheckInstalledFilesAsync();

            await api.Received(1).ReportRunningVersionAsync("house", Running, Arg.Any<AddonInfo?>(), null);
            service.FilesReplacedDiskVersion.ShouldBeNull();
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [TestMethod]
    public async Task WhenTheLoggerFailsOnEveryCall_TheReplacedFilesAreStillReported_AndTheCheckDoesNotThrow()
    {
        string folder = TempFolder();
        try
        {
            WriteBuild(folder, Running, "one");
            IAppUpdateApiClient api = Substitute.For<IAppUpdateApiClient>();
            AppUpdateService service = Service(api, logger: new ThrowingLogger());
            service.SetInstallFolderForTest(folder);

            WriteBuild(folder, Newer, "a longer second build");
            await service.CheckInstalledFilesAsync();

            await api.Received(1).ReportRunningVersionAsync("house", Running, Arg.Any<AddonInfo?>(), Newer);
            service.FilesReplacedDiskVersion.ShouldBe(Newer);

            // The next 30-second look must run as well: a failing logger must not have ended anything.
            await service.CheckInstalledFilesAsync();
            await api.Received(1).ReportRunningVersionAsync("house", Running, Arg.Any<AddonInfo?>(), Newer);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    // ---- Which desired versions are acted on --------------------------------------------------------------------------

    [TestMethod]
    public void OnlyAnOlderBuildStamp_IsOlder()
    {
        AppUpdateService.IsOlderBuild("20261203081344", "20261203082947").ShouldBeTrue("the 08:35 rollback");
        AppUpdateService.IsOlderBuild("20261203133914", "20261203120000").ShouldBeFalse();
        AppUpdateService.IsOlderBuild(Running, Running).ShouldBeFalse();
        AppUpdateService.IsOlderBuild("1.2.3", "2.0.0").ShouldBeFalse("only build stamps are compared");
        AppUpdateService.IsOlderBuild("20261203081344", null).ShouldBeFalse("a build with no version file has nothing to be older than");
    }

    [TestMethod]
    public async Task ADesiredVersionOlderThanTheRunningOne_IsClearedAndNeverApplied()
    {
        IAppUpdateApiClient api = Substitute.For<IAppUpdateApiClient>();
        api.GetDesiredVersionAsync("house").Returns("20261203081344");

        await Service(api).CheckAndApplyUpdateAsync();

        await api.Received(1).AcknowledgeUpdateAsync("house");
        await api.DidNotReceive().GetDownloadUrlAsync(Arg.Any<string>());
        await api.DidNotReceive().ReportUpdateProgressAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>());
    }

    [TestMethod]
    public async Task TheDesiredVersionBeingTheRunningOne_IsAcknowledgedNotApplied()
    {
        IAppUpdateApiClient api = Substitute.For<IAppUpdateApiClient>();
        api.GetDesiredVersionAsync("house").Returns(Running);

        await Service(api).CheckAndApplyUpdateAsync();

        await api.Received(1).AcknowledgeUpdateAsync("house");
        await api.DidNotReceive().GetDownloadUrlAsync(Arg.Any<string>());
    }

    [TestMethod]
    public async Task NothingDesired_DoesNothing()
    {
        IAppUpdateApiClient api = Substitute.For<IAppUpdateApiClient>();
        api.GetDesiredVersionAsync("house").Returns((string?)null);

        await Service(api).CheckAndApplyUpdateAsync();

        await api.DidNotReceive().AcknowledgeUpdateAsync(Arg.Any<string>());
        await api.DidNotReceive().ReportUpdateProgressAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>());
    }

    // ---- Reporting progress, and failing visibly ----------------------------------------------------------------------

    [TestMethod]
    public async Task ANewerVersionWithNoDownload_IsReceived_ThenReportedAsFailedWithWhy()
    {
        IAppUpdateApiClient api = Substitute.For<IAppUpdateApiClient>();
        api.GetDesiredVersionAsync("house").Returns(Newer);
        api.GetDownloadUrlAsync(Newer).Returns((string?)null);

        await Service(api).CheckAndApplyUpdateAsync(fromSignal: true);

        Received.InOrder(() =>
        {
            api.ReportUpdateProgressAsync("house", Newer, AppUpdateStages.Received, null);
            api.ReportUpdateProgressAsync("house", Newer, AppUpdateStages.Failed, Arg.Is<string?>(d => d != null && d.Contains("download")));
        });
    }

    [TestMethod]
    public async Task AFailureToDownload_IsReportedAsFailed_WithTheErrorsType()
    {
        IAppUpdateApiClient api = Substitute.For<IAppUpdateApiClient>();
        api.GetDesiredVersionAsync("house").Returns(Newer);
        api.GetDownloadUrlAsync(Newer).Returns(Task.FromException<string?>(new HttpRequestException("Not Found")));

        await Service(api).CheckAndApplyUpdateAsync(fromSignal: true);

        await api.Received(1).ReportUpdateProgressAsync("house", Newer, AppUpdateStages.Failed, Arg.Is<string?>(d => d != null && d.Contains("HttpRequestException") && d.Contains("Not Found")));
    }

    [TestMethod]
    public async Task WhenTheWebsiteCannotBeToldTheProgress_TheUpdateStillGoesOn()
    {
        IAppUpdateApiClient api = Substitute.For<IAppUpdateApiClient>();
        api.GetDesiredVersionAsync("house").Returns(Newer);
        api.GetDownloadUrlAsync(Newer).Returns((string?)null);
        api.ReportUpdateProgressAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>())
            .Returns(Task.FromException(new HttpRequestException("offline")));

        await Should.NotThrowAsync(() => Service(api).CheckAndApplyUpdateAsync(fromSignal: true));

        await api.Received(1).GetDownloadUrlAsync(Newer);
    }

    [TestMethod]
    public async Task AVersionJustApplied_IsRefusedAgain_AndTheWebsiteIsToldWhy()
    {
        string folder = TempFolder();
        try
        {
            ManualTime time = new(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
            UpdateAttemptLog attempts = new(folder, time, NullLogger<UpdateAttemptLog>.Instance);
            attempts.RecordApplied(Newer);

            IAppUpdateApiClient api = Substitute.For<IAppUpdateApiClient>();
            api.GetDesiredVersionAsync("house").Returns(Newer);

            await Service(api, time, attempts).CheckAndApplyUpdateAsync(fromSignal: true);

            await api.DidNotReceive().GetDownloadUrlAsync(Arg.Any<string>());
            await api.Received(1).ReportUpdateProgressAsync("house", Newer, AppUpdateStages.Failed, Arg.Is<string?>(d => d != null && d.Contains("already applied")));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    // ---- The poll backs off after a failure; a signal never waits ------------------------------------------------------

    [TestMethod]
    public async Task AfterAFailure_ThePollLeavesTheUpdateAlone_ButASignalDoesNot_AndThePollReturnsWhenTheWaitIsOver()
    {
        ManualTime time = new(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        IAppUpdateApiClient api = Substitute.For<IAppUpdateApiClient>();
        api.GetDesiredVersionAsync("house").Returns(Newer);
        api.GetDownloadUrlAsync(Newer).Returns((string?)null);
        AppUpdateService service = Service(api, time);

        await service.CheckAndApplyUpdateAsync();
        await api.Received(1).GetDownloadUrlAsync(Newer);

        time.Advance(AppUpdateService.PollingInterval);
        await service.CheckAndApplyUpdateAsync();
        await api.Received(1).GetDownloadUrlAsync(Newer);

        await service.CheckAndApplyUpdateAsync(fromSignal: true);
        await api.Received(2).GetDownloadUrlAsync(Newer);

        // That second failure doubled the wait; after the longer one the poll tries again.
        time.Advance(AppUpdateService.FailureBackoff[1]);
        await service.CheckAndApplyUpdateAsync();
        await api.Received(3).GetDownloadUrlAsync(Newer);
    }

    [TestMethod]
    public void TheBackoffGrowsAndEndsAtAnHour()
    {
        AppUpdateService.FailureBackoff.ShouldBe(AppUpdateService.FailureBackoff.OrderBy(span => span).ToArray());
        AppUpdateService.FailureBackoff[^1].ShouldBe(TimeSpan.FromHours(1));
        AppUpdateService.PollingInterval.ShouldBeLessThanOrEqualTo(TimeSpan.FromMinutes(5), "a lost signal must not cost an hour again");
    }

    // ---- A missed signal is looked for when the connection returns -----------------------------------------------------

    [TestMethod]
    public async Task TheServiceChecksAgain_WhenTheSignalRConnectionIsRestored()
    {
        ISignalRConnectionService signalR = Substitute.For<ISignalRConnectionService>();
        IAppUpdateApiClient api = Substitute.For<IAppUpdateApiClient>();
        IGracefulShutdownService shutdown = Substitute.For<IGracefulShutdownService>();
        shutdown.ShutdownToken.Returns(new CancellationToken(true)); // so the background loops end at once
        AppUpdateService service = Service(api, signalR: signalR, shutdown: shutdown);

        service.Initialize();
        signalR.Received(1).On("update-available", Arg.Any<Func<System.Text.Json.JsonElement, Task>>());
        await api.DidNotReceive().GetDesiredVersionAsync(Arg.Any<string>());

        signalR.ConnectionRestored += Raise.Event<Func<Task>>();

        await api.Received(1).GetDesiredVersionAsync("house");
    }

    [TestMethod]
    public void TheStagesTheAppMayReport_AreNotTheOnesTheServerWrites()
    {
        AppUpdateStages.IsAppReported(AppUpdateStages.Received).ShouldBeTrue();
        AppUpdateStages.IsAppReported(AppUpdateStages.Downloading).ShouldBeTrue();
        AppUpdateStages.IsAppReported(AppUpdateStages.Applying).ShouldBeTrue();
        AppUpdateStages.IsAppReported(AppUpdateStages.Restarting).ShouldBeTrue();
        AppUpdateStages.IsAppReported(AppUpdateStages.Failed).ShouldBeTrue();
        AppUpdateStages.IsAppReported(AppUpdateStages.Requested).ShouldBeFalse();
        AppUpdateStages.IsAppReported(AppUpdateStages.Running).ShouldBeFalse();
        AppUpdateStages.IsAppReported("nonsense").ShouldBeFalse();
        AppUpdateStages.IsAppReported(null).ShouldBeFalse();
    }
}

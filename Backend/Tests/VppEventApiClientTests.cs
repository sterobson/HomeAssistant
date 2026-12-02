using HomeAssistant.Services.Energy.Vpp;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace HomeAssistant.Tests;

/// <summary>
/// Pins the request the app sends for stored VPP events. The Functions app's GET (<c>VppEventFunctions</c>) answers 400
/// for a window over 400 days, and the app asked for 407 (400 back, 7 ahead) until 2026-12-02.
/// </summary>
[TestClass]
public sealed class VppEventApiClientTests
{
    /// <summary>The Functions app's own limit.</summary>
    private static readonly TimeSpan ServerMaxWindow = TimeSpan.FromDays(400);

    private static readonly DateTimeOffset Now = new(2026, 12, 2, 8, 15, 0, TimeSpan.Zero);

    [TestMethod]
    public void TheUrl_UsesTheParameterNamesAndIsoFormatTheFunctionsAppParses()
    {
        string url = VppEventApiClient.BuildEventsUrl("house 1+2", Now.AddDays(-10), Now.AddDays(7));

        url.ShouldStartWith("/api/vpp-events?houseId=house%201%2B2&from=");
        System.Collections.Specialized.NameValueCollection query = HttpUtility.ParseQueryString(url[(url.IndexOf('?') + 1)..]);
        query["houseId"].ShouldBe("house 1+2");
        DateTimeOffset.Parse(query["from"]!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)
            .ShouldBe(Now.AddDays(-10));
        DateTimeOffset.Parse(query["to"]!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal)
            .ShouldBe(Now.AddDays(7));
        url.ShouldNotContain("+0", Case.Sensitive); // an unencoded offset would arrive as a space
        query["from"].ShouldEndWith("Z");
    }

    [TestMethod]
    public void TheUrl_ConvertsALocalOffsetToUtc()
    {
        DateTimeOffset local = new(2026, 7, 1, 12, 0, 0, TimeSpan.FromHours(1));
        string url = VppEventApiClient.BuildEventsUrl("h", local, local.AddDays(1));

        System.Collections.Specialized.NameValueCollection query = HttpUtility.ParseQueryString(url[(url.IndexOf('?') + 1)..]);
        query["from"].ShouldStartWith("2026-07-01T11:00:00");
        query["from"].ShouldEndWith("Z");
    }

    [TestMethod]
    public void TheWindowTheServiceAsksForAtStartup_FitsWithinTheServersLimit()
    {
        // VppEventService asks for KeepFor back and 7 days ahead.
        string url = VppEventApiClient.BuildEventsUrl("h", Now - VppEventService.KeepFor, Now.AddDays(7));

        WindowOf(url).ShouldBeLessThanOrEqualTo(ServerMaxWindow);
    }

    [TestMethod]
    public void AShortWindow_IsLeftAlone()
    {
        string url = VppEventApiClient.BuildEventsUrl("h", Now.AddDays(-31), Now.AddDays(2));

        WindowOf(url).ShouldBe(TimeSpan.FromDays(33));
    }

    [TestMethod]
    public async Task GetEventsAsync_SendsAWindowTheServerAccepts_AndReadsTheAnswer()
    {
        CapturingHandler handler = new(HttpStatusCode.OK, "{\"events\":[{\"id\":\"e1\"}]}");
        VppEventApiClient client = new(new HttpClient(handler) { BaseAddress = new Uri("https://example.test") }, NullLogger<VppEventApiClient>.Instance);

        List<HomeAssistant.Shared.Energy.VppEventDto>? events = await client.GetEventsAsync("h", Now - VppEventService.KeepFor, Now.AddDays(7));

        events.ShouldNotBeNull();
        events.Count.ShouldBe(1);
        handler.RequestUri.ShouldNotBeNull();
        WindowOf(handler.RequestUri.PathAndQuery).ShouldBeLessThanOrEqualTo(ServerMaxWindow);
    }

    private static TimeSpan WindowOf(string url)
    {
        System.Collections.Specialized.NameValueCollection query = HttpUtility.ParseQueryString(url[(url.IndexOf('?') + 1)..]);
        DateTimeOffset from = DateTimeOffset.Parse(query["from"]!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        DateTimeOffset to = DateTimeOffset.Parse(query["to"]!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        return to - from;
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;

        public CapturingHandler(HttpStatusCode status, string body)
        {
            _status = status;
            _body = body;
        }

        public Uri? RequestUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(_status) { Content = new StringContent(_body) });
        }
    }
}

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Arivi.MetaInfo;
using Arivi.Trackers;
using Xunit;
using static Arivi.Tests.Support.BencodeBuilder;

namespace Arivi.Tests.Trackers;

public class HttpTrackerClientTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public Uri LastUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Body(byte[] body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new ByteArrayContent(body) };

    private static AnnounceRequest MakeRequest(string url = "http://tracker.test/announce", AnnounceEvent ev = AnnounceEvent.Started)
    {
        Assert.True(InfoHash.TryCreate(Enumerable.Range(0, 20).Select(i => (byte)(i * 13)).ToArray(), out InfoHash hash));
        return new AnnounceRequest(url, hash, "-AR0001-123456789012"u8.ToArray(), 6881, 5, 10, 1000, ev, 50);
    }

    [Fact]
    public void BuildsAUrlWithPercentEncodedBinaryFields()
    {
        string url = HttpTrackerClient.BuildUrl(MakeRequest());

        // Bytes that are letters or digits (0x34 '4', 0x41 'A', 0x4E 'N', 0x68 'h', 0x75 'u') stay readable; the rest are %XX.
        Assert.Contains("info_hash=%00%0D%1A%274AN%5Bhu%82%8F%9C%A9%B6%C3%D0%DD%EA%F7", url);
        Assert.Contains("peer_id=-AR0001-123456789012", url);                 // unreserved characters stay as they are
        Assert.Contains("port=6881&uploaded=5&downloaded=10&left=1000&compact=1&numwant=50&event=started", url);
        Assert.StartsWith("http://tracker.test/announce?", url);
    }

    [Fact]
    public void AppendsToAnExistingQueryAndOmitsTheEventForRegularAnnounces()
    {
        string url = HttpTrackerClient.BuildUrl(MakeRequest("http://t.test/a?key=1", AnnounceEvent.None));

        Assert.StartsWith("http://t.test/a?key=1&info_hash=", url);
        Assert.DoesNotContain("event=", url);
    }

    [Fact]
    public void ParsesCompactIpv4AndIpv6Peers()
    {
        byte[] ipv4 = [192, 168, 1, 5, 0x1A, 0xE1,   10, 0, 0, 1, 0x00, 0x50,   1, 2, 3, 4, 0x00, 0x00,   9, 9];     // port 0 and a partial entry are skipped
        byte[] ipv6 = [.. IPAddress.IPv6Loopback.GetAddressBytes(), 0x1F, 0x90];

        AnnounceResponse response = HttpTrackerClient.ParseResponse(
            Dict(("interval", Int(900)), ("min interval", Int(60)), ("peers", Str(ipv4)), ("peers6", Str(ipv6))));

        Assert.True(response.Success);
        Assert.Equal(TimeSpan.FromSeconds(900), response.Interval);
        Assert.Equal(TimeSpan.FromSeconds(60), response.MinInterval);
        Assert.Equal(
            new[] { "192.168.1.5:6881", "10.0.0.1:80", "[::1]:8080" },
            response.Peers.Select(p => p.ToString()).ToArray());
    }

    [Fact]
    public void ParsesTheDictionaryPeerFormat()
    {
        byte[] peers = List(
            Dict(("ip", Str("203.0.113.7")), ("port", Int(51413))),
            Dict(("ip", Str("not an ip")), ("port", Int(1))),
            Dict(("ip", Str("203.0.113.8")), ("port", Int(70000))));

        AnnounceResponse response = HttpTrackerClient.ParseResponse(Dict(("interval", Int(10)), ("peers", peers)));

        Assert.Equal("203.0.113.7:51413", Assert.Single(response.Peers).ToString());
    }

    [Fact]
    public void ReportsTrackerFailuresAndGarbageAsFailedResponses()
    {
        AnnounceResponse refused = HttpTrackerClient.ParseResponse(Dict(("failure reason", Str("torrent not registered"))));
        Assert.False(refused.Success);
        Assert.Contains("torrent not registered", refused.Error);

        Assert.False(HttpTrackerClient.ParseResponse(Ascii("this is not bencode")).Success);
        Assert.False(HttpTrackerClient.ParseResponse(List(Int(1))).Success);
    }

    [Fact]
    public async Task AnnouncesOverHttpAndReturnsPeers()
    {
        var handler = new StubHandler(_ => Body(Dict(("interval", Int(1800)), ("peers", Str(new byte[] { 127, 0, 0, 1, 0x1A, 0xE1 })))));
        var client = new HttpTrackerClient(new HttpClient(handler));

        AnnounceResponse response = await client.AnnounceAsync(MakeRequest());

        Assert.True(response.Success);
        Assert.Equal("127.0.0.1:6881", Assert.Single(response.Peers).ToString());
        Assert.Contains("info_hash=", handler.LastUri.Query);
    }

    [Fact]
    public async Task TurnsEveryKindOfFailureIntoAFailedResult()
    {
        var serverError = new HttpTrackerClient(new HttpClient(new StubHandler(_ => Body([], HttpStatusCode.InternalServerError))));
        Assert.False((await serverError.AnnounceAsync(MakeRequest())).Success);

        var networkDown = new HttpTrackerClient(new HttpClient(new StubHandler(_ => throw new HttpRequestException("connection refused"))));
        AnnounceResponse down = await networkDown.AnnounceAsync(MakeRequest());
        Assert.False(down.Success);
        Assert.Contains("connection refused", down.Error);

        var udp = new HttpTrackerClient(new HttpClient(new StubHandler(_ => Body([]))));
        AnnounceResponse unsupported = await udp.AnnounceAsync(MakeRequest("udp://tracker.test:80"));
        Assert.False(unsupported.Success);
        Assert.Contains("Unsupported", unsupported.Error);

        var tooBig = new HttpTrackerClient(new HttpClient(new StubHandler(_ => Body(new byte[2 * 1024 * 1024]))));
        Assert.False((await tooBig.AnnounceAsync(MakeRequest())).Success);
    }

    [Fact]
    public async Task ATimeoutIsAFailedResultNotAnException()
    {
        var hang = new StubHandler(_ => throw new TaskCanceledException("timeout"));
        var client = new HttpTrackerClient(new HttpClient(hang), timeout: TimeSpan.FromSeconds(1));

        Assert.False((await client.AnnounceAsync(MakeRequest())).Success);
    }
}

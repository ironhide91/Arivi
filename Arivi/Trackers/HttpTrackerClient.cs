using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Arivi.Bencode;

namespace Arivi.Trackers;

/// <summary>
/// HTTP/HTTPS tracker announces (BEP 3, with compact peer lists from BEP 23 and IPv6 peers from BEP 7).
/// UDP trackers (BEP 15) are not supported yet and are reported as a failure so the caller moves on to the next tracker.
/// </summary>
public sealed class HttpTrackerClient(HttpClient http, TimeSpan? timeout = null) : ITrackerClient
{
    private const int MaxResponseBytes = 1 << 20;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    public async ValueTask<AnnounceResponse> AnnounceAsync(AnnounceRequest request, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out Uri baseUri) ||
            baseUri.Scheme is not ("http" or "https"))
            return AnnounceResponse.Failure($"Unsupported tracker URL: {request.Url}");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout ?? DefaultTimeout);

        try
        {
            using HttpResponseMessage response = await http
                .GetAsync(BuildUrl(request), HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return AnnounceResponse.Failure($"Tracker returned HTTP {(int)response.StatusCode}");

            byte[] body = await ReadLimitedAsync(response.Content, cts.Token).ConfigureAwait(false);
            return body is null ? AnnounceResponse.Failure("Tracker response is too large") : ParseResponse(body);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
        {
            return AnnounceResponse.Failure($"Announce failed: {ex.Message}");
        }
    }

    /// <summary>Builds the announce URL. The info-hash and peer id are raw bytes, so they are percent-encoded byte by byte.</summary>
    public static string BuildUrl(AnnounceRequest request)
    {
        var url = new StringBuilder(request.Url);
        url.Append(request.Url.Contains('?') ? '&' : '?');
        url.Append("info_hash=").Append(PercentEncode(request.InfoHash.Bytes.Span));
        url.Append("&peer_id=").Append(PercentEncode(request.PeerId.Span));
        url.Append("&port=").Append(request.Port);
        url.Append("&uploaded=").Append(request.Uploaded);
        url.Append("&downloaded=").Append(request.Downloaded);
        url.Append("&left=").Append(request.Left);
        url.Append("&compact=1&numwant=").Append(request.NumWant);

        string eventName = request.Event switch
        {
            AnnounceEvent.Started => "started",
            AnnounceEvent.Completed => "completed",
            AnnounceEvent.Stopped => "stopped",
            _ => null,
        };

        if (eventName is not null)
            url.Append("&event=").Append(eventName);

        return url.ToString();
    }

    public static string PercentEncode(ReadOnlySpan<byte> bytes)
    {
        var text = new StringBuilder(bytes.Length * 3);
        foreach (byte b in bytes)
        {
            bool unreserved = b is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9'
                or (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~';

            if (unreserved)
                text.Append((char)b);
            else
                text.Append('%').Append(b.ToString("X2"));
        }

        return text.ToString();
    }

    /// <summary>Parses a bencoded announce response (also usable on its own, e.g. in tests).</summary>
    public static AnnounceResponse ParseResponse(byte[] body)
    {
        ParseResult parsed = BencodeReader.Parse(body);
        if (!parsed.Success)
            return AnnounceResponse.Failure($"Tracker sent invalid bencode: {parsed.Message}");

        if (parsed.Document.Root is not BDictionary root)
            return AnnounceResponse.Failure("Tracker response is not a dictionary");

        if (root.TryGetValue("failure reason", out BString failure))
            return AnnounceResponse.Failure($"Tracker refused: {failure.Utf8String}");

        long interval = root.TryGetValue("interval", out BInteger i) ? i.Value : 0;
        long minInterval = root.TryGetValue("min interval", out BInteger m) ? m.Value : 0;

        var peers = new List<IPEndPoint>();
        if (root.TryGetValue("peers", out BString compact))
            AddCompactPeers(compact.Bytes.Span, 4, peers);
        else if (root.TryGetValue("peers", out BList dictionaryModel))
            AddDictionaryPeers(dictionaryModel, peers);

        if (root.TryGetValue("peers6", out BString compact6))
            AddCompactPeers(compact6.Bytes.Span, 16, peers);

        return new AnnounceResponse(
            true,
            null,
            TimeSpan.FromSeconds(Math.Clamp(interval, 0, 24 * 3600)),
            TimeSpan.FromSeconds(Math.Clamp(minInterval, 0, 24 * 3600)),
            peers);
    }

    // Compact form: repeated (address, 2-byte big-endian port). A trailing partial entry is ignored.
    private static void AddCompactPeers(ReadOnlySpan<byte> data, int addressLength, List<IPEndPoint> peers)
    {
        int entry = addressLength + 2;
        for (int offset = 0; offset + entry <= data.Length; offset += entry)
        {
            int port = (data[offset + addressLength] << 8) | data[offset + addressLength + 1];
            if (port != 0)
                peers.Add(new IPEndPoint(new IPAddress(data.Slice(offset, addressLength)), port));
        }
    }

    private static void AddDictionaryPeers(BList list, List<IPEndPoint> peers)
    {
        foreach (BValue item in list)
        {
            if (item is BDictionary peer &&
                peer.TryGetValue("ip", out BString ip) &&
                peer.TryGetValue("port", out BInteger port) &&
                port.Value is > 0 and <= ushort.MaxValue &&
                IPAddress.TryParse(ip.Utf8String, out IPAddress address))
            {
                peers.Add(new IPEndPoint(address, (int)port.Value));
            }
        }
    }

    // Returns null if the body exceeds the limit.
    private static async Task<byte[]> ReadLimitedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];

        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
                return null;

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}

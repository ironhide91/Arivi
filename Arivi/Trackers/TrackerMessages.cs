using System;
using System.Collections.Generic;
using System.Net;
using Arivi.MetaInfo;

namespace Arivi.Trackers;

public enum AnnounceEvent
{
    /// <summary>A regular periodic update.</summary>
    None,
    Started,
    Completed,
    Stopped,
}

public sealed record AnnounceRequest(
    string Url,
    InfoHash InfoHash,
    ReadOnlyMemory<byte> PeerId,
    int Port,
    long Uploaded,
    long Downloaded,
    long Left,
    AnnounceEvent Event,
    int NumWant);

/// <summary>A tracker's answer, or the reason there was none. Announcing never throws.</summary>
public sealed record AnnounceResponse(
    bool Success,
    string Error,
    TimeSpan Interval,
    TimeSpan MinInterval,
    IReadOnlyList<IPEndPoint> Peers)
{
    public static AnnounceResponse Failure(string error) =>
        new(false, error, TimeSpan.Zero, TimeSpan.Zero, Array.Empty<IPEndPoint>());
}

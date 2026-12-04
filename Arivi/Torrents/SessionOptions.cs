using Arivi.Peers;
using Arivi.Trackers;

namespace Arivi.Torrents;

public sealed record SessionOptions
{
    /// <summary>Upper bound on connected plus connecting peers.</summary>
    public int MaxPeers { get; init; } = 50;

    /// <summary>The port reported to trackers (where we would accept connections).</summary>
    public int ListenPort { get; init; } = 6881;

    /// <summary>How often the torrent refills request pipelines and reports transfer totals to the tracker.</summary>
    public int TickIntervalMs { get; init; } = 1000;

    /// <summary>How many peers to ask trackers for.</summary>
    public int AnnounceNumWant { get; init; } = 50;

    /// <summary>How many received messages a peer may have delivered but not yet processed; beyond this the connection stops reading (backpressure).</summary>
    public int PeerInboundWindow { get; init; } = 64;

    public TorrentConfig Torrent { get; init; } = new();
    public PeerTimeouts Peer { get; init; } = new();
    public TrackerTimings Tracker { get; init; } = new();

    /// <summary>Seeds the randomness (piece tie-breaks, optimistic unchoke, peer id); null for a random seed.</summary>
    public int? RandomSeed { get; init; }
}

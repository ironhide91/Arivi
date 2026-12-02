using Arivi.Peers;
using Arivi.Trackers;
using Arivi.Wire;

namespace Arivi.Torrents;

public enum TorrentState
{
    Stopped,

    /// <summary>Hashing existing data to see which pieces we already have.</summary>
    Checking,

    Downloading,

    /// <summary>Every piece is present; we only serve others.</summary>
    Seeding,

    /// <summary>Something went wrong that stopped the torrent (storage failure). See <see cref="TorrentFsm.Error"/>; a new start retries.</summary>
    Error,
}

/// <param name="MaxRequestsPerPeer">How many blocks may be outstanding per peer (the request pipeline depth).</param>
/// <param name="MaxActivePieces">Cap on pieces being assembled at once; bounds memory to roughly this many piece buffers.</param>
/// <param name="ChokeIntervalMs">How often the unchoke set is recomputed.</param>
/// <param name="UnchokeSlots">Regular unchoke slots (one extra optimistic slot is added on top).</param>
public sealed record TorrentConfig(
    int MaxRequestsPerPeer = 8,
    int MaxActivePieces = 32,
    int ChokeIntervalMs = 10_000,
    int UnchokeSlots = 4);

// ------------------------------------------------------------------ events in

public abstract record TorrentEvent;

public sealed record StartRequested : TorrentEvent;
public sealed record StopRequested : TorrentEvent;

/// <summary>The startup scan finished; <paramref name="Have"/> holds the pieces found intact.</summary>
public sealed record HashCheckFinished(Bitfield Have) : TorrentEvent;

/// <summary>A connection exists (handshake may still be pending).</summary>
public sealed record PeerJoined(int PeerId) : TorrentEvent;

public sealed record PeerNotified(int PeerId, PeerNotification Notification) : TorrentEvent;

/// <summary>A completed piece was verified (and, if <paramref name="Ok"/>, written to storage).</summary>
public sealed record PieceStored(int Piece, bool Ok) : TorrentEvent;

public sealed record StorageFailed(string Error) : TorrentEvent;

// ------------------------------------------------------------------ commands out

public abstract record TorrentCommand;

public sealed record BeginHashCheck : TorrentCommand;

/// <summary>Hash the piece; if it matches, write it. <paramref name="Buffer"/> came from <see cref="System.Buffers.ArrayPool{T}.Shared"/>
/// and the executor must return it when done.</summary>
public sealed record VerifyAndStore(int Piece, byte[] Buffer, int Length) : TorrentCommand;

/// <summary>Read a block from storage and give it to the peer as a <see cref="ServeBlock"/>.</summary>
public sealed record ServeBlockRequest(int PeerId, int Piece, int Begin, int Length) : TorrentCommand;

public sealed record SendToPeer(int PeerId, PeerInput Input) : TorrentCommand;

public sealed record NotifyTracker(AnnounceEvent Event) : TorrentCommand;

public sealed record ReportError(string Message) : TorrentCommand;

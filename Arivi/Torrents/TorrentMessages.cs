using System.IO.Pipelines;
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

    /// <summary>Something went wrong that stopped the torrent (storage failure). See <see cref="TorrentData.Error"/>; a new start retries.</summary>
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

/// <summary>What the torrent FSM carries between messages. Peers, picker and buffers are owned by the actor itself.</summary>
public sealed record TorrentData
{
    /// <summary>Why the torrent is in <see cref="TorrentState.Error"/>; null otherwise.</summary>
    public string Error { get; init; }
}

// ------------------------------------------------------------------ messages in

public sealed record StartRequested;

/// <summary>Disconnects everyone and tells the trackers. The sender gets <see cref="Akka.Done"/> back.</summary>
public sealed record StopRequested;

/// <summary>An established connection to adopt (an accepted one, or one dialled elsewhere).</summary>
public sealed record AddPeer(IDuplexPipe Pipe, bool IsInitiator);

// Results of background work, posted back to the actor by the task that did it:

/// <summary>The startup scan finished; <paramref name="Have"/> holds the pieces found intact.</summary>
public sealed record HashCheckFinished(Bitfield Have);

/// <summary>A completed piece was verified (and, if <paramref name="Ok"/>, written to storage).</summary>
public sealed record PieceStored(int Piece, bool Ok);

public sealed record StorageFailed(string Error);

public sealed record ConnectSucceeded(IDuplexPipe Pipe);
public sealed record ConnectFailed;

using System;
using System.Collections.Generic;
using Arivi.MetaInfo;
using Arivi.Wire;

namespace Arivi.Torrents;

/// <summary>What happened to a block handed to <see cref="PiecePicker.OnBlockReceived"/>.</summary>
public enum BlockOutcome
{
    /// <summary>Useful block; the piece still has blocks outstanding.</summary>
    Accepted,

    /// <summary>Useful block, and it was the last one: the piece is ready to be verified.</summary>
    PieceComplete,

    /// <summary>We already had this block.</summary>
    Duplicate,

    /// <summary>Not a block we were working on (finished piece, bad offset or size).</summary>
    Unexpected,
}

/// <summary>
/// Decides which blocks to request from which peer. Plain, single-threaded logic (the torrent state machine owns it):
/// finishes pieces already started before starting new ones, starts new pieces rarest-first with a random tie-break,
/// and caps how many pieces are in flight so memory stays bounded.
/// Not implemented: endgame mode (duplicate requests for the last blocks).
/// </summary>
public sealed class PiecePicker
{
    public const int BlockSize = 16 * 1024;

    private enum BlockState : byte { Missing, Requested, Received }

    private sealed class Progress
    {
        public Progress(int blocks)
        {
            States = new BlockState[blocks];
            Owners = new int[blocks];
        }

        public BlockState[] States { get; }
        public int[] Owners { get; }   // peer that was asked for each Requested block
        public int Received { get; set; }
    }

    private readonly Torrent _torrent;
    private readonly Random _random;
    private readonly int _maxActivePieces;
    private readonly Bitfield _have;
    private readonly int[] _availability;
    private readonly Progress[] _progress;
    private readonly List<int> _active = [];
    private readonly Dictionary<int, Bitfield> _peers = [];

    public PiecePicker(Torrent torrent, Random random, int maxActivePieces = 32)
    {
        _torrent = torrent;
        _random = random;
        _maxActivePieces = Math.Max(1, maxActivePieces);
        _have = new Bitfield(torrent.PieceCount);
        _availability = new int[torrent.PieceCount];
        _progress = new Progress[torrent.PieceCount];
    }

    /// <summary>Pieces we have verified. Do not modify.</summary>
    public Bitfield Have => _have;

    public bool IsComplete => _have.IsComplete;

    /// <summary>Pieces started but not yet verified (their data is being collected or checked).</summary>
    public int ActivePieces => _active.Count;

    /// <summary>How many known peers have <paramref name="piece"/>.</summary>
    public int Availability(int piece) => (uint)piece < (uint)_availability.Length ? _availability[piece] : 0;

    /// <summary>Marks a piece as already present (resume).</summary>
    public void MarkHave(int piece)
    {
        if (_have.Set(piece))
            DropProgress(piece);
    }

    // ---------------------------------------------------------------- peers

    /// <summary>Records everything a peer has (its Bitfield message). Replaces anything known before.</summary>
    public void SetPeerPieces(int peerId, Bitfield pieces)
    {
        if (pieces.Length != _torrent.PieceCount)
            return;

        RemoveAvailability(peerId);
        _peers[peerId] = pieces;

        for (int piece = 0; piece < pieces.Length; piece++)
        {
            if (pieces.Get(piece))
                _availability[piece]++;
        }
    }

    /// <summary>Records that a peer announced a piece (its Have message).</summary>
    public void PeerHas(int peerId, int piece)
    {
        if ((uint)piece >= (uint)_torrent.PieceCount)
            return;

        if (!_peers.TryGetValue(peerId, out Bitfield pieces))
            _peers[peerId] = pieces = new Bitfield(_torrent.PieceCount);

        if (pieces.Set(piece))
            _availability[piece]++;
    }

    /// <summary>Forgets a peer and returns the blocks it was asked for to the pool of missing blocks.</summary>
    public void RemovePeer(int peerId)
    {
        RemoveAvailability(peerId);
        _peers.Remove(peerId);

        foreach (int piece in _active)
        {
            Progress progress = _progress[piece];
            for (int block = 0; block < progress.States.Length; block++)
            {
                if (progress.States[block] == BlockState.Requested && progress.Owners[block] == peerId)
                    progress.States[block] = BlockState.Missing;
            }
        }
    }

    /// <summary>True if the peer has a piece we still need.</summary>
    public bool IsInterestedIn(int peerId) =>
        _peers.TryGetValue(peerId, out Bitfield pieces) && pieces.ContainsAnyNotIn(_have);

    /// <summary>True if the peer has every piece.</summary>
    public bool PeerIsSeed(int peerId) => _peers.TryGetValue(peerId, out Bitfield pieces) && pieces.IsComplete;

    // ---------------------------------------------------------------- picking

    /// <summary>
    /// Chooses up to <paramref name="maxBlocks"/> blocks to ask <paramref name="peerId"/> for, marks them requested,
    /// appends them to <paramref name="output"/>, and returns how many were added.
    /// </summary>
    public int PickBlocks(int peerId, int maxBlocks, List<BlockRequest> output)
    {
        if (maxBlocks <= 0 || !_peers.TryGetValue(peerId, out Bitfield peer))
            return 0;

        int added = 0;

        // Finish what is already started before opening new pieces.
        foreach (int piece in _active)
        {
            if (added >= maxBlocks)
                break;

            if (peer.Get(piece))
                added += Assign(piece, peerId, maxBlocks - added, output);
        }

        while (added < maxBlocks && _active.Count < _maxActivePieces)
        {
            int piece = PickRarest(peer);
            if (piece < 0)
                break;

            _progress[piece] = new Progress(BlockCount(piece));
            _active.Add(piece);
            added += Assign(piece, peerId, maxBlocks - added, output);
        }

        return added;
    }

    // ---------------------------------------------------------------- results

    public BlockOutcome OnBlockReceived(int piece, int begin, int length)
    {
        if ((uint)piece >= (uint)_torrent.PieceCount || _progress[piece] is not { } progress)
            return BlockOutcome.Unexpected;

        if (begin < 0 || begin % BlockSize != 0)
            return BlockOutcome.Unexpected;

        int block = begin / BlockSize;
        if (block >= progress.States.Length || length != BlockLength(piece, block))
            return BlockOutcome.Unexpected;

        if (progress.States[block] == BlockState.Received)
            return BlockOutcome.Duplicate;

        progress.States[block] = BlockState.Received;
        progress.Received++;

        return progress.Received == progress.States.Length ? BlockOutcome.PieceComplete : BlockOutcome.Accepted;
    }

    /// <summary>Gives a requested block back (request timed out or the peer dropped it).</summary>
    public void ReleaseBlock(int piece, int begin)
    {
        if ((uint)piece >= (uint)_torrent.PieceCount || _progress[piece] is not { } progress || begin < 0)
            return;

        int block = begin / BlockSize;
        if (block < progress.States.Length && progress.States[block] == BlockState.Requested)
            progress.States[block] = BlockState.Missing;
    }

    /// <summary>
    /// Reports the verification result of a completed piece. On success the piece is ours; on failure
    /// all its blocks are forgotten so it will be downloaded again from scratch.
    /// </summary>
    public void OnPieceVerified(int piece, bool ok)
    {
        if ((uint)piece >= (uint)_torrent.PieceCount)
            return;

        if (ok)
            _have.Set(piece);

        DropProgress(piece);
    }

    // ---------------------------------------------------------------- helpers

    private int Assign(int piece, int peerId, int max, List<BlockRequest> output)
    {
        Progress progress = _progress[piece];
        int added = 0;

        for (int block = 0; block < progress.States.Length && added < max; block++)
        {
            if (progress.States[block] != BlockState.Missing)
                continue;

            progress.States[block] = BlockState.Requested;
            progress.Owners[block] = peerId;
            output.Add(new BlockRequest(piece, block * BlockSize, BlockLength(piece, block)));
            added++;
        }

        return added;
    }

    // One pass over all pieces: lowest availability wins, ties broken uniformly at random (reservoir sampling).
    private int PickRarest(Bitfield peer)
    {
        int best = -1, bestAvailability = int.MaxValue, ties = 0;

        for (int piece = 0; piece < _torrent.PieceCount; piece++)
        {
            if (_have.Get(piece) || _progress[piece] is not null || !peer.Get(piece))
                continue;

            int availability = _availability[piece];
            if (availability < bestAvailability)
            {
                best = piece;
                bestAvailability = availability;
                ties = 1;
            }
            else if (availability == bestAvailability && _random.Next(++ties) == 0)
            {
                best = piece;
            }
        }

        return best;
    }

    private void RemoveAvailability(int peerId)
    {
        if (!_peers.TryGetValue(peerId, out Bitfield pieces))
            return;

        for (int piece = 0; piece < pieces.Length; piece++)
        {
            if (pieces.Get(piece))
                _availability[piece]--;
        }
    }

    private void DropProgress(int piece)
    {
        if (_progress[piece] is null)
            return;

        _progress[piece] = null;
        _active.Remove(piece);
    }

    private int BlockCount(int piece) => (_torrent.GetPieceSize(piece) + BlockSize - 1) / BlockSize;

    private int BlockLength(int piece, int block) => Math.Min(BlockSize, _torrent.GetPieceSize(piece) - block * BlockSize);
}

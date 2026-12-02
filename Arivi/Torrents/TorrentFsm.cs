using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using Arivi.MetaInfo;
using Arivi.Peers;
using Arivi.Trackers;
using Arivi.Wire;

namespace Arivi.Torrents;

/// <summary>
/// The state machine for one torrent: Stopped → Checking → Downloading → Seeding (or Error).
/// It is the brain that sits above the per-peer machines: it turns what peers report into piece requests, collects
/// blocks into pieces, asks for verification, announces completed pieces, and decides who to unchoke.
/// Pure and single-threaded like the other machines: no I/O, no timers, no exceptions. It reads events and the clock and
/// appends <see cref="TorrentCommand"/>s that a host (see TorrentSession) carries out.
/// </summary>
public sealed class TorrentFsm
{
    private sealed class PeerInfo
    {
        public bool Ready;
        public bool PeerChoking = true;
        public bool PeerInterested;
        public bool AmInterested;
        public bool AmChoking = true;
        public int Outstanding;
        public long Downloaded;
        public long Uploaded;
        public long DownloadedAtRound;
        public long UploadedAtRound;
    }

    private sealed record PieceBuffer(byte[] Data, int Size);

    private readonly Torrent _torrent;
    private readonly TorrentConfig _config;
    private readonly Random _random;
    private readonly Choker _choker;
    private readonly Dictionary<int, PeerInfo> _peers = [];
    private readonly Dictionary<int, PieceBuffer> _buffers = [];

    private PiecePicker _picker;
    private long _haveBytes;
    private long _lastChokeRound;

    public TorrentFsm(Torrent torrent, TorrentConfig config, Random random)
    {
        _torrent = torrent;
        _config = config;
        _random = random;
        _choker = new Choker(random, config.UnchokeSlots);
        _picker = new PiecePicker(torrent, random, config.MaxActivePieces);
    }

    public TorrentState State { get; private set; } = TorrentState.Stopped;

    /// <summary>Why the torrent is in <see cref="TorrentState.Error"/>; null otherwise.</summary>
    public string Error { get; private set; }

    public Bitfield Have => _picker.Have;
    public int PeerCount => _peers.Count;

    /// <summary>Payload bytes received in blocks we asked for.</summary>
    public long Downloaded { get; private set; }

    /// <summary>Payload bytes we agreed to serve.</summary>
    public long Uploaded { get; private set; }

    /// <summary>Bytes still missing.</summary>
    public long Left => _torrent.TotalLength - _haveBytes;

    // ---------------------------------------------------------------- input

    public void Handle(TorrentEvent input, long nowMs, List<TorrentCommand> output)
    {
        switch (input)
        {
            // A failed torrent can be retried (for example after freeing disk space).
            case StartRequested when State is TorrentState.Stopped or TorrentState.Error:
                Error = null;
                State = TorrentState.Checking;
                output.Add(new BeginHashCheck());
                break;

            case StopRequested:
                Stop(output);
                break;

            case HashCheckFinished finished when State == TorrentState.Checking:
                OnHashCheckFinished(finished.Have, nowMs, output);
                break;

            case PeerJoined joined:
                if (State is TorrentState.Downloading or TorrentState.Seeding)
                    _peers[joined.PeerId] = new PeerInfo();
                else
                    output.Add(new SendToPeer(joined.PeerId, new Disconnect("Torrent is not running")));
                break;

            case PeerNotified notified:
                if (_peers.TryGetValue(notified.PeerId, out PeerInfo peer))
                    OnPeer(notified.PeerId, peer, notified.Notification, output);
                break;

            case PieceStored stored:
                OnPieceStored(stored, output);
                break;

            case StorageFailed failed:
                Fail(failed.Error, output);
                break;
        }
    }

    /// <summary>Advances the clock: refills request pipelines and, every <see cref="TorrentConfig.ChokeIntervalMs"/>, re-chooses who to unchoke.</summary>
    public void Tick(long nowMs, List<TorrentCommand> output)
    {
        if (State is not (TorrentState.Downloading or TorrentState.Seeding))
            return;

        foreach ((int id, PeerInfo peer) in _peers)
            TryRequest(id, peer, output);

        if (nowMs - _lastChokeRound >= _config.ChokeIntervalMs)
        {
            _lastChokeRound = nowMs;
            RunChoker(output);
        }
    }

    // ---------------------------------------------------------------- lifecycle

    private void OnHashCheckFinished(Bitfield have, long nowMs, List<TorrentCommand> output)
    {
        for (int piece = 0; piece < have.Length; piece++)
        {
            if (have.Get(piece))
                _picker.MarkHave(piece);
        }

        _haveBytes = 0;
        for (int piece = 0; piece < _picker.Have.Length; piece++)
        {
            if (_picker.Have.Get(piece))
                _haveBytes += _torrent.GetPieceSize(piece);
        }

        _lastChokeRound = nowMs;
        State = _picker.IsComplete ? TorrentState.Seeding : TorrentState.Downloading;
        output.Add(new NotifyTracker(AnnounceEvent.Started));
    }

    private void Stop(List<TorrentCommand> output)
    {
        if (State == TorrentState.Stopped)
            return;

        bool wasRunning = State is TorrentState.Downloading or TorrentState.Seeding;
        ReleaseEverything("Torrent stopped", output);

        if (wasRunning)
            output.Add(new NotifyTracker(AnnounceEvent.Stopped));

        State = TorrentState.Stopped;
    }

    private void Fail(string error, List<TorrentCommand> output)
    {
        if (State == TorrentState.Error)
            return;

        ReleaseEverything("Torrent failed", output);
        Error = error;
        State = TorrentState.Error;
        output.Add(new ReportError(error));
    }

    // Disconnects every peer, frees buffers and forgets in-progress pieces (verified pieces are kept).
    private void ReleaseEverything(string reason, List<TorrentCommand> output)
    {
        foreach (int id in _peers.Keys)
            output.Add(new SendToPeer(id, new Disconnect(reason)));

        _peers.Clear();

        foreach (PieceBuffer buffer in _buffers.Values)
            ArrayPool<byte>.Shared.Return(buffer.Data);

        _buffers.Clear();

        Bitfield have = _picker.Have;
        _picker = new PiecePicker(_torrent, _random, _config.MaxActivePieces);
        for (int piece = 0; piece < have.Length; piece++)
        {
            if (have.Get(piece))
                _picker.MarkHave(piece);
        }
    }

    // ---------------------------------------------------------------- peer notifications

    private void OnPeer(int id, PeerInfo peer, PeerNotification notification, List<TorrentCommand> output)
    {
        switch (notification)
        {
            case HandshakeCompleted:
                peer.Ready = true;
                if (_picker.Have.Count > 0)
                    output.Add(new SendToPeer(id, new SendBitfield(_picker.Have.Clone())));
                break;

            case BitfieldReceived bitfield:
                _picker.SetPeerPieces(id, bitfield.Pieces);
                OnPeerPiecesChanged(id, peer, output);
                break;

            case HaveReceived have:
                _picker.PeerHas(id, have.Piece);
                OnPeerPiecesChanged(id, peer, output);
                break;

            case ChokedUs:
                peer.PeerChoking = true;
                break;

            case UnchokedUs:
                peer.PeerChoking = false;
                TryRequest(id, peer, output);
                break;

            case PeerInterestChanged interest:
                peer.PeerInterested = interest.Interested;
                if (interest.Interested)
                    UnchokeIfSlotFree(id, peer, output);
                break;

            case BlockReceived block:
                OnBlock(id, peer, block, output);
                break;

            case BlockRequested request:
                if (_picker.Have.Get(request.Piece))
                {
                    peer.Uploaded += request.Length;
                    Uploaded += request.Length;
                    output.Add(new ServeBlockRequest(id, request.Piece, request.Begin, request.Length));
                }
                break;

            case RequestsDropped dropped:
                foreach (BlockRequest block in dropped.Blocks)
                    _picker.ReleaseBlock(block.Piece, block.Begin);

                peer.Outstanding = Math.Max(0, peer.Outstanding - dropped.Blocks.Count);
                break;

            case Closed:
                _picker.RemovePeer(id);
                _peers.Remove(id);
                break;
        }
    }

    private void OnPeerPiecesChanged(int id, PeerInfo peer, List<TorrentCommand> output)
    {
        UpdateInterest(id, peer, output);

        if (State == TorrentState.Seeding && _picker.PeerIsSeed(id))
            output.Add(new SendToPeer(id, new Disconnect("Both sides are seeds")));
        else
            TryRequest(id, peer, output);
    }

    private void OnBlock(int id, PeerInfo peer, BlockReceived block, List<TorrentCommand> output)
    {
        peer.Outstanding = Math.Max(0, peer.Outstanding - 1);

        BlockOutcome outcome = _picker.OnBlockReceived(block.Piece, block.Begin, block.Data.Length);
        if (outcome is BlockOutcome.Accepted or BlockOutcome.PieceComplete)
        {
            peer.Downloaded += block.Data.Length;
            Downloaded += block.Data.Length;

            if (!_buffers.TryGetValue(block.Piece, out PieceBuffer buffer))
            {
                int size = _torrent.GetPieceSize(block.Piece);
                buffer = new PieceBuffer(ArrayPool<byte>.Shared.Rent(size), size);
                _buffers[block.Piece] = buffer;
            }

            block.Data.Span.CopyTo(buffer.Data.AsSpan(block.Begin));

            if (outcome == BlockOutcome.PieceComplete)
            {
                _buffers.Remove(block.Piece);                 // ownership passes to whoever runs the command
                output.Add(new VerifyAndStore(block.Piece, buffer.Data, buffer.Size));
            }
        }

        TryRequest(id, peer, output);
    }

    private void OnPieceStored(PieceStored stored, List<TorrentCommand> output)
    {
        if (State is not (TorrentState.Downloading or TorrentState.Seeding))
            return;

        _picker.OnPieceVerified(stored.Piece, stored.Ok);

        if (stored.Ok)
        {
            _haveBytes += _torrent.GetPieceSize(stored.Piece);

            foreach ((int id, PeerInfo peer) in _peers)
            {
                if (peer.Ready)
                    output.Add(new SendToPeer(id, new AnnounceHave(stored.Piece)));
            }

            if (_picker.IsComplete && State == TorrentState.Downloading)
            {
                State = TorrentState.Seeding;
                output.Add(new NotifyTracker(AnnounceEvent.Completed));

                foreach (int id in _peers.Keys.Where(_picker.PeerIsSeed))
                    output.Add(new SendToPeer(id, new Disconnect("Both sides are seeds")));
            }
        }

        // A failed piece starts over; either way, interest and request pipelines may have changed.
        foreach ((int id, PeerInfo peer) in _peers)
        {
            UpdateInterest(id, peer, output);
            TryRequest(id, peer, output);
        }
    }

    // ---------------------------------------------------------------- requesting

    private void UpdateInterest(int id, PeerInfo peer, List<TorrentCommand> output)
    {
        bool interested = State == TorrentState.Downloading && _picker.IsInterestedIn(id);
        if (interested == peer.AmInterested)
            return;

        peer.AmInterested = interested;
        output.Add(new SendToPeer(id, new SetInterested(interested)));
    }

    private void TryRequest(int id, PeerInfo peer, List<TorrentCommand> output)
    {
        if (State != TorrentState.Downloading || !peer.Ready || peer.PeerChoking || !peer.AmInterested)
            return;

        int room = _config.MaxRequestsPerPeer - peer.Outstanding;
        if (room <= 0)
            return;

        var blocks = new List<BlockRequest>(room);
        int picked = _picker.PickBlocks(id, room, blocks);
        if (picked == 0)
            return;

        peer.Outstanding += picked;
        output.Add(new SendToPeer(id, new RequestBlocks(blocks)));
    }

    // ---------------------------------------------------------------- choking

    private void RunChoker(List<TorrentCommand> output)
    {
        bool seeding = State == TorrentState.Seeding;
        var candidates = new List<ChokeCandidate>();

        foreach ((int id, PeerInfo peer) in _peers)
        {
            if (!peer.Ready)
                continue;

            // Rate = bytes moved since the last round, in the direction that matters for our current role.
            long rate = seeding ? peer.Uploaded - peer.UploadedAtRound : peer.Downloaded - peer.DownloadedAtRound;
            peer.UploadedAtRound = peer.Uploaded;
            peer.DownloadedAtRound = peer.Downloaded;
            candidates.Add(new ChokeCandidate(id, peer.PeerInterested, rate));
        }

        HashSet<int> unchoked = _choker.SelectUnchoked(candidates);

        foreach (ChokeCandidate candidate in candidates)
        {
            PeerInfo peer = _peers[candidate.PeerId];
            bool shouldChoke = !unchoked.Contains(candidate.PeerId);
            if (peer.AmChoking == shouldChoke)
                continue;

            peer.AmChoking = shouldChoke;
            output.Add(new SendToPeer(candidate.PeerId, new SetChoking(shouldChoke)));
        }
    }

    // Don't make a newly interested peer wait for the next round when there is a free slot.
    private void UnchokeIfSlotFree(int id, PeerInfo peer, List<TorrentCommand> output)
    {
        if (!peer.Ready || !peer.AmChoking || _peers.Values.Count(p => !p.AmChoking) >= _config.UnchokeSlots)
            return;

        peer.AmChoking = false;
        output.Add(new SendToPeer(id, new SetChoking(false)));
    }
}

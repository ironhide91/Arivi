using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Arivi.MetaInfo;
using Arivi.Peers;
using Arivi.Storage;
using Arivi.Trackers;
using Arivi.Wire;

namespace Arivi.Torrents;

/// <summary>
/// Creates the <see cref="Props"/> of one peer actor. The default builds a <see cref="PeerFsm"/> over a
/// <see cref="PeerConnection"/>; tests substitute probe actors so the torrent can be tested without sockets.
/// </summary>
public delegate Props PeerPropsFactory(int peerId, IActorRef owner, IDuplexPipe pipe, bool isInitiator);

/// <summary>
/// One torrent as an Akka FSM: Stopped → Checking → Downloading → Seeding (or Error), and the parent of its peer
/// actors (<see cref="PeerFsm"/>) and tracker actor (<see cref="TrackerFsm"/>).
/// <para>
/// It turns what peers report into piece requests, collects blocks into pieces, asks for verification, announces
/// completed pieces and decides who to unchoke. Slow work (hashing, disk, dialling) runs on other tasks and comes
/// back as messages, so the actor itself never blocks. Periodic work uses two repeating timers that exist only while
/// the torrent is running: <c>tick</c> (refill requests, report totals) and <c>choke</c> (re-choose who to unchoke).
/// </para>
/// <para>
/// Peers, the piece picker and piece buffers are mutable and owned by this actor alone; the FSM data holds only what
/// decides behaviour (the error).
/// </para>
/// </summary>
public sealed class TorrentFsm : FSM<TorrentState, TorrentData>
{
    private sealed record Tick;
    private sealed record ChokeRound;

    private sealed class PeerInfo(IActorRef peer)
    {
        public IActorRef Ref { get; } = peer;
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
    private readonly IPieceStore _store;
    private readonly IPeerConnector _connector;
    private readonly SessionOptions _options;
    private readonly SessionStatus _status;
    private readonly Func<TimeSpan> _clock;
    private readonly IResumeStore _resume;
    private readonly PeerPropsFactory _peerProps;
    private readonly Random _random;
    private readonly byte[] _peerId;
    private readonly Choker _choker;
    private readonly IActorRef _tracker;
    private readonly CancellationTokenSource _cts = new();

    private readonly Dictionary<int, PeerInfo> _peers = [];
    private readonly Dictionary<int, PieceBuffer> _buffers = [];
    private readonly List<(IDuplexPipe Pipe, bool IsInitiator)> _waitingPeers = [];
    private readonly HashSet<IPEndPoint> _triedEndpoints = [];

    private PiecePicker _picker;
    private long _haveBytes;
    private long _downloaded;
    private long _uploaded;
    private int _nextPeerId;
    private int _connecting;

    // Resume data: written when verified pieces change (at most every ResumeSaveIntervalMs) and when the torrent stops or
    // finishes. One save runs at a time; the actor only starts them and hears when they are done.
    private bool _resumeDirty;
    private bool _resumeSaving;
    private TimeSpan _lastResumeSave;
    private IActorRef _stopAsker;

    private sealed record ResumeSaved;

    /// <param name="tracker">Null for no tracker (peers then come only from <see cref="AddPeer"/>).</param>
    /// <param name="connector">Null to never dial out.</param>
    /// <param name="clock">A monotonic clock handed to peer actors, injectable so tests control time.</param>
    /// <param name="resumeStore">Where verified-piece records are kept; null to always hash existing data on start.</param>
    /// <param name="peerProps">How to build a peer actor; null for the real thing.</param>
    public TorrentFsm(
        Torrent torrent,
        IPieceStore store,
        ITrackerClient tracker,
        IPeerConnector connector,
        SessionOptions options,
        SessionStatus status,
        Func<TimeSpan> clock,
        IResumeStore resumeStore = null,
        PeerPropsFactory peerProps = null)
    {
        _torrent = torrent;
        _store = store;
        _connector = connector;
        _options = options;
        _status = status;
        _clock = clock;
        _resume = resumeStore;
        _peerProps = peerProps ?? DefaultPeerProps;

        _random = options.RandomSeed is { } seed ? new Random(seed) : new Random();
        _peerId = PeerIdGenerator.Create(_random);
        _choker = new Choker(_random, options.Torrent.UnchokeSlots);
        _picker = new PiecePicker(torrent, _random, options.Torrent.MaxActivePieces);

        if (tracker is not null)
        {
            IActorRef owner = Self;
            byte[] peerId = _peerId;
            InfoHash infoHash = torrent.InfoHash;
            List<IReadOnlyList<string>> tiers = TrackerFsm.TiersFor(torrent, _random);
            int port = options.ListenPort, numWant = options.AnnounceNumWant;
            TrackerTimings timings = options.Tracker;

            _tracker = Context.ActorOf(
                Props.Create(() => new TrackerFsm(owner, tracker, infoHash, peerId, port, numWant, tiers, timings)),
                "tracker");
        }

        StartWith(TorrentState.Stopped, new TorrentData());

        When(TorrentState.Stopped, OnStoppedOrError);
        When(TorrentState.Error, OnStoppedOrError);
        When(TorrentState.Checking, OnChecking);
        When(TorrentState.Downloading, OnRunning);
        When(TorrentState.Seeding, OnRunning);
        WhenUnhandled(OnUnhandled);

        OnTransition(OnTransitioned);
        Initialize();
    }

    // The biggest message this torrent can legitimately need: a block (peers may use up to 32 KiB) or a full bitfield, plus headers.
    // Anything larger is hostile or broken, and is rejected before it is buffered.
    private int MaxMessageLength => Math.Max(32 * 1024, (_torrent.PieceCount + 7) / 8) + 16;

    /// <summary>Pieces verified so far.</summary>
    public Bitfield Have => _picker.Have;

    /// <summary>Connected peers (admitted, whether or not they have finished the handshake).</summary>
    public int PeerCount => _peers.Count;

    private bool Seeding => _picker.IsComplete;
    /// <summary>Bytes still missing.</summary>
    public long Left => _torrent.TotalLength - _haveBytes;

    // A supervisor decision: a peer actor that throws is stopped, never restarted (a restart would forget its connection).
    // Its termination is handled like a closed connection.
    protected override SupervisorStrategy SupervisorStrategy() => new OneForOneStrategy(_ => Directive.Stop);

    protected override bool Receive(object message)
    {
        bool handled = base.Receive(message);
        _status.Update(StateName, _peers.Count, _downloaded, _uploaded, StateData?.Error);
        return handled;
    }

    protected override void PostStop()
    {
        _cts.Cancel();

        foreach (PieceBuffer buffer in _buffers.Values)
            ArrayPool<byte>.Shared.Return(buffer.Data);
        _buffers.Clear();

        foreach ((IDuplexPipe pipe, _) in _waitingPeers)
            CompleteQuietly(pipe);
        _waitingPeers.Clear();

        _status.FinishedSource.TrySetResult(StateName);
        base.PostStop();
    }

    // ---------------------------------------------------------------- Stopped / Error

    private State<TorrentState, TorrentData> OnStoppedOrError(Event<TorrentData> e)
    {
        switch (e.FsmEvent)
        {
            // A failed torrent can be retried (for example after freeing disk space).
            case StartRequested:
                Self.Tell(new StartChecking());
                return GoTo(TorrentState.Checking).Using(new TorrentData());

            case AddPeer add:
                AdmitOrQueue(add.Pipe, add.IsInitiator);
                return Stay();

            default:
                return null;
        }
    }

    private sealed record StartChecking;

    // ---------------------------------------------------------------- Checking

    private State<TorrentState, TorrentData> OnChecking(Event<TorrentData> e)
    {
        switch (e.FsmEvent)
        {
            case StartChecking:
                HashCheck();
                return Stay();

            case HashCheckFinished finished:
                return OnHashCheckFinished(finished.Have);

            case AddPeer add:
                _waitingPeers.Add((add.Pipe, add.IsInitiator));
                return Stay();

            default:
                return null;
        }
    }

    private State<TorrentState, TorrentData> OnHashCheckFinished(Bitfield have)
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

        TellTracker(new TrackerStart());

        _resumeDirty = true;        // a full scan is expensive: record its result straight away
        SaveResume();

        return GoTo(_picker.IsComplete ? TorrentState.Seeding : TorrentState.Downloading);
    }

    // ---------------------------------------------------------------- Downloading / Seeding

    private State<TorrentState, TorrentData> OnRunning(Event<TorrentData> e)
    {
        switch (e.FsmEvent)
        {
            case AddPeer add:
                AdmitOrQueue(add.Pipe, add.IsInitiator);
                return Stay();

            case PeerNotified notified:
                if (_peers.TryGetValue(notified.PeerId, out PeerInfo peer))
                    OnPeer(notified.PeerId, peer, notified.Notification);
                return Stay();

            case Terminated terminated:
                // A peer actor that died without saying goodbye is treated as a closed connection.
                foreach (KeyValuePair<int, PeerInfo> entry in _peers.Where(p => p.Value.Ref.Equals(terminated.ActorRef)).ToList())
                    RemovePeer(entry.Key, entry.Value);
                return Stay();

            case PieceStored stored:
                return OnPieceStored(stored);

            case PeersDiscovered discovered:
                ConnectTo(discovered.Peers);
                return Stay();

            case Tick:
                foreach ((int id, PeerInfo info) in _peers)
                    TryRequest(id, info);

                TellTracker(null);   // refresh the totals the tracker will report

                if (_resumeDirty && _clock() - _lastResumeSave >= TimeSpan.FromMilliseconds(_options.ResumeSaveIntervalMs))
                    SaveResume();

                return Stay();

            case ChokeRound:
                RunChoker();
                return Stay();

            default:
                return null;
        }
    }

    // ---------------------------------------------------------------- anything else

    private State<TorrentState, TorrentData> OnUnhandled(Event<TorrentData> e)
    {
        switch (e.FsmEvent)
        {
            case StopRequested:
                return StopTorrent();

            case StorageFailed failed when StateName is TorrentState.Checking or TorrentState.Downloading or TorrentState.Seeding:
                return FailTorrent(failed.Error);

            case ConnectSucceeded connected:
                _connecting--;
                AdmitOrQueue(connected.Pipe, isInitiator: true);
                return Stay();

            case ConnectFailed:
                _connecting--;
                return Stay();

            case ResumeSaved:
                return OnResumeSaved();

            default:
                return Stay();   // stale results and notifications from a torrent that has since stopped
        }
    }

    private void OnTransitioned(TorrentState from, TorrentState to)
    {
        // Akka reports the initial state as a transition into itself; that is not a change.
        if (from == to)
            return;

        bool wasRunning = from is TorrentState.Downloading or TorrentState.Seeding;
        bool isRunning = to is TorrentState.Downloading or TorrentState.Seeding;

        if (!wasRunning && isRunning)
        {
            SetTimer("tick", new Tick(), TimeSpan.FromMilliseconds(Math.Max(1, _options.TickIntervalMs)), repeat: true);
            SetTimer("choke", new ChokeRound(), TimeSpan.FromMilliseconds(Math.Max(1, _options.Torrent.ChokeIntervalMs)), repeat: true);
            AdmitWaitingPeers();
        }
        else if (wasRunning && !isRunning)
        {
            CancelTimer("tick");
            CancelTimer("choke");
        }

        if (to is TorrentState.Seeding or TorrentState.Error or TorrentState.Stopped)
            _status.FinishedSource.TrySetResult(to);
    }

    // ---------------------------------------------------------------- stopping and failing

    private State<TorrentState, TorrentData> StopTorrent()
    {
        if (StateName == TorrentState.Stopped)
            return Stay().Replying(Akka.Done.Instance);

        bool wasRunning = StateName is TorrentState.Downloading or TorrentState.Seeding;
        ReleaseEverything("Torrent stopped");

        if (wasRunning)
            TellTracker(new TrackerStop());

        if (wasRunning && _resume is not null)
        {
            // Answer only once the final resume record is on disk, so a caller that disposes right after StopAsync loses nothing.
            _stopAsker = Sender;
            _resumeDirty = true;
            SaveResume();
            return GoTo(TorrentState.Stopped).Using(new TorrentData());
        }

        return GoTo(TorrentState.Stopped).Using(new TorrentData()).Replying(Akka.Done.Instance);
    }

    private State<TorrentState, TorrentData> FailTorrent(string error)
    {
        bool wasRunning = StateName is TorrentState.Downloading or TorrentState.Seeding;
        ReleaseEverything("Torrent failed");

        if (wasRunning)
        {
            TellTracker(new TrackerStop());
            SaveResume();       // the verified pieces are still good
        }

        return GoTo(TorrentState.Error).Using(new TorrentData { Error = error });
    }

    // Disconnects every peer, frees buffers and forgets in-progress pieces (verified pieces are kept).
    private void ReleaseEverything(string reason)
    {
        foreach (PeerInfo peer in _peers.Values)
        {
            Context.Unwatch(peer.Ref);
            peer.Ref.Tell(new Disconnect(reason));
        }

        _peers.Clear();

        foreach (PieceBuffer buffer in _buffers.Values)
            ArrayPool<byte>.Shared.Return(buffer.Data);
        _buffers.Clear();

        Bitfield have = _picker.Have;
        _picker = new PiecePicker(_torrent, _random, _options.Torrent.MaxActivePieces);
        for (int piece = 0; piece < have.Length; piece++)
        {
            if (have.Get(piece))
                _picker.MarkHave(piece);
        }
    }

    // ---------------------------------------------------------------- peer notifications

    private void OnPeer(int id, PeerInfo peer, PeerNotification notification)
    {
        switch (notification)
        {
            case HandshakeCompleted:
                peer.Ready = true;
                if (_picker.Have.Count > 0)
                    peer.Ref.Tell(new SendBitfield(_picker.Have.Clone()));
                break;

            case BitfieldReceived bitfield:
                _picker.SetPeerPieces(id, bitfield.Pieces);
                OnPeerPiecesChanged(id, peer);
                break;

            case HaveReceived have:
                _picker.PeerHas(id, have.Piece);
                OnPeerPiecesChanged(id, peer);
                break;

            case ChokedUs:
                peer.PeerChoking = true;
                break;

            case UnchokedUs:
                peer.PeerChoking = false;
                TryRequest(id, peer);
                break;

            case PeerInterestChanged interest:
                peer.PeerInterested = interest.Interested;
                if (interest.Interested)
                    UnchokeIfSlotFree(peer);
                break;

            case BlockReceived block:
                OnBlock(id, peer, block);
                break;

            case BlockRequested request:
                if (_picker.Have.Get(request.Piece))
                {
                    peer.Uploaded += request.Length;
                    _uploaded += request.Length;
                    ServeBlock(peer, request.Piece, request.Begin, request.Length);
                }
                break;

            case RequestsDropped dropped:
                foreach (BlockRequest block in dropped.Blocks)
                    _picker.ReleaseBlock(block.Piece, block.Begin);

                peer.Outstanding = Math.Max(0, peer.Outstanding - dropped.Blocks.Count);
                break;

            case Closed:
                RemovePeer(id, peer);
                break;
        }
    }

    private void RemovePeer(int id, PeerInfo peer)
    {
        _picker.RemovePeer(id);
        _peers.Remove(id);
        Context.Unwatch(peer.Ref);
    }

    private void OnPeerPiecesChanged(int id, PeerInfo peer)
    {
        UpdateInterest(id, peer);

        if (Seeding && _picker.PeerIsSeed(id))
            peer.Ref.Tell(new Disconnect("Both sides are seeds"));
        else
            TryRequest(id, peer);
    }

    private void OnBlock(int id, PeerInfo peer, BlockReceived block)
    {
        peer.Outstanding = Math.Max(0, peer.Outstanding - 1);

        BlockOutcome outcome = _picker.OnBlockReceived(block.Piece, block.Begin, block.Data.Length);
        if (outcome is BlockOutcome.Accepted or BlockOutcome.PieceComplete)
        {
            peer.Downloaded += block.Data.Length;
            _downloaded += block.Data.Length;

            if (!_buffers.TryGetValue(block.Piece, out PieceBuffer buffer))
            {
                int size = _torrent.GetPieceSize(block.Piece);
                buffer = new PieceBuffer(ArrayPool<byte>.Shared.Rent(size), size);
                _buffers[block.Piece] = buffer;
            }

            block.Data.Span.CopyTo(buffer.Data.AsSpan(block.Begin));

            if (outcome == BlockOutcome.PieceComplete)
            {
                _buffers.Remove(block.Piece);                // ownership passes to the verification task, which returns the buffer
                VerifyAndStore(block.Piece, buffer.Data, buffer.Size);
            }
        }

        TryRequest(id, peer);
    }

    private State<TorrentState, TorrentData> OnPieceStored(PieceStored stored)
    {
        _picker.OnPieceVerified(stored.Piece, stored.Ok);

        bool finished = false;
        if (stored.Ok)
        {
            _haveBytes += _torrent.GetPieceSize(stored.Piece);
            _resumeDirty = true;

            foreach (PeerInfo peer in _peers.Values)
            {
                if (peer.Ready)
                    peer.Ref.Tell(new AnnounceHave(stored.Piece));
            }

            if (_picker.IsComplete && StateName == TorrentState.Downloading)
            {
                finished = true;
                TellTracker(new TrackerCompleted());
                SaveResume();

                foreach ((int id, PeerInfo peer) in _peers)
                {
                    if (_picker.PeerIsSeed(id))
                        peer.Ref.Tell(new Disconnect("Both sides are seeds"));
                }
            }
        }

        // A failed piece starts over; either way, interest and request pipelines may have changed.
        foreach ((int id, PeerInfo peer) in _peers)
        {
            UpdateInterest(id, peer);
            TryRequest(id, peer);
        }

        return finished ? GoTo(TorrentState.Seeding) : Stay();
    }

    // ---------------------------------------------------------------- requesting

    private void UpdateInterest(int id, PeerInfo peer)
    {
        bool interested = !Seeding && _picker.IsInterestedIn(id);
        if (interested == peer.AmInterested)
            return;

        peer.AmInterested = interested;
        peer.Ref.Tell(new SetInterested(interested));
    }

    private void TryRequest(int id, PeerInfo peer)
    {
        if (Seeding || !peer.Ready || peer.PeerChoking || !peer.AmInterested)
            return;

        int room = _options.Torrent.MaxRequestsPerPeer - peer.Outstanding;
        if (room <= 0)
            return;

        var blocks = new List<BlockRequest>(room);
        int picked = _picker.PickBlocks(id, room, blocks);
        if (picked == 0)
            return;

        peer.Outstanding += picked;
        peer.Ref.Tell(new RequestBlocks(blocks));
    }

    // ---------------------------------------------------------------- choking

    private void RunChoker()
    {
        bool seeding = Seeding;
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
            peer.Ref.Tell(new SetChoking(shouldChoke));
        }
    }

    // Don't make a newly interested peer wait for the next round when there is a free slot.
    private void UnchokeIfSlotFree(PeerInfo peer)
    {
        if (!peer.Ready || !peer.AmChoking || _peers.Values.Count(p => !p.AmChoking) >= _options.Torrent.UnchokeSlots)
            return;

        peer.AmChoking = false;
        peer.Ref.Tell(new SetChoking(false));
    }

    // ---------------------------------------------------------------- peers

    private void AdmitOrQueue(IDuplexPipe pipe, bool isInitiator)
    {
        switch (StateName)
        {
            case TorrentState.Downloading or TorrentState.Seeding:
                AddPeerNow(pipe, isInitiator);
                break;

            case TorrentState.Error:
                CompleteQuietly(pipe);
                break;

            default:
                _waitingPeers.Add((pipe, isInitiator));   // admitted once the torrent is running
                break;
        }
    }

    private void AdmitWaitingPeers()
    {
        (IDuplexPipe Pipe, bool IsInitiator)[] waiting = [.. _waitingPeers];
        _waitingPeers.Clear();

        foreach ((IDuplexPipe pipe, bool isInitiator) in waiting)
            AddPeerNow(pipe, isInitiator);
    }

    private void AddPeerNow(IDuplexPipe pipe, bool isInitiator)
    {
        if (_peers.Count >= _options.MaxPeers)
        {
            CompleteQuietly(pipe);
            return;
        }

        int id = ++_nextPeerId;
        IActorRef peer = Context.ActorOf(_peerProps(id, Self, pipe, isInitiator), $"peer-{id}");

        Context.Watch(peer);
        _peers[id] = new PeerInfo(peer);
        peer.Tell(new SocketConnected());
    }

    // The real peer: a PeerFsm over a PeerConnection that delivers its events straight into the peer actor's mailbox.
    // `window` bounds how many unacknowledged events may be in flight, which is the backpressure into TCP.
    private Props DefaultPeerProps(int id, IActorRef owner, IDuplexPipe pipe, bool isInitiator)
    {
        Torrent torrent = _torrent;
        byte[] peerId = _peerId;
        PeerTimeouts timeouts = _options.Peer;
        Func<TimeSpan> clock = _clock;
        int window = _options.PeerInboundWindow;
        int maxMessageLength = MaxMessageLength;

        Func<IActorRef, IPeerWire> wireFactory = self => new PeerConnection(
            pipe,
            input =>
            {
                self.Tell(input);
                return ValueTask.CompletedTask;
            },
            maxMessageLength: maxMessageLength,
            inboundWindow: window);

        return Props.Create(() => new PeerFsm(id, owner, torrent, peerId, isInitiator, timeouts, clock, wireFactory));
    }

    private void ConnectTo(IReadOnlyList<IPEndPoint> endpoints)
    {
        if (_connector is null)
            return;

        IActorRef self = Self;

        foreach (IPEndPoint endpoint in endpoints)
        {
            if (_peers.Count + _connecting + _waitingPeers.Count >= _options.MaxPeers)
                break;

            // Each endpoint is tried once per run; a refused peer is not retried on every announce.
            if (!_triedEndpoints.Add(endpoint))
                continue;

            _connecting++;
            _ = Task.Run(async () =>
            {
                IDuplexPipe pipe = null;
                try
                {
                    pipe = await _connector.ConnectAsync(endpoint, _cts.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // connectors must not throw; if one does, treat it as a failed connection
                }

                self.Tell(pipe is null ? new ConnectFailed() : new ConnectSucceeded(pipe));
            });
        }
    }

    private static void CompleteQuietly(IDuplexPipe pipe)
    {
        try
        {
            pipe.Input.Complete();
            pipe.Output.Complete();
        }
        catch (Exception)
        {
            // nothing useful to do about a transport that fails to close
        }
    }

    // ---------------------------------------------------------------- tracker

    // Sends the latest totals, then the optional message, so every announce reports current numbers.
    private void TellTracker(object message)
    {
        if (_tracker is null)
            return;

        _tracker.Tell(new StatsUpdate(_uploaded, _downloaded, Left));
        if (message is not null)
            _tracker.Tell(message);
    }

    // ---------------------------------------------------------------- resume data

    // Flushes the stored pieces to disk first, so the record never claims a piece that a power cut could still lose,
    // then saves the set of verified pieces with the content fingerprint taken after the flush.
    private void SaveResume()
    {
        if (_resume is null || _resumeSaving)
            return;

        _resumeSaving = true;
        _resumeDirty = false;
        Bitfield snapshot = _picker.Have.Clone();
        IActorRef self = Self;

        _ = Task.Run(async () =>
        {
            try
            {
                IoResult flush = await _store.FlushAsync(_cts.Token).ConfigureAwait(false);
                if (flush.Success)
                    await _resume.SaveAsync(_torrent, snapshot, _store.Fingerprint(), _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // stopping
            }
            catch (Exception)
            {
                // resume data is an optimisation: a failed save only costs a slower next start
            }
            finally
            {
                self.Tell(new ResumeSaved());
            }
        });
    }

    private State<TorrentState, TorrentData> OnResumeSaved()
    {
        _resumeSaving = false;
        _lastResumeSave = _clock();

        if (_stopAsker is null)
            return Stay();

        // A stop is waiting for the final record. If pieces were verified while a save was in flight, save once more.
        if (_resumeDirty)
        {
            SaveResume();
            return Stay();
        }

        _stopAsker.Tell(Akka.Done.Instance);
        _stopAsker = null;
        return Stay();
    }

    // ---------------------------------------------------------------- background work (results come back as messages)

    private void HashCheck()
    {
        IActorRef self = Self;

        _ = Task.Run(async () =>
        {
            try
            {
                Bitfield have = _store.IsNew
                    ? new Bitfield(_torrent.PieceCount)
                    : await TryResumeAsync().ConfigureAwait(false)
                      ?? await PieceScanner.ScanAsync(_torrent, _store, _cts.Token).ConfigureAwait(false);

                self.Tell(new HashCheckFinished(have));
            }
            catch (OperationCanceledException)
            {
                // stopping
            }
            catch (Exception ex)
            {
                self.Tell(new StorageFailed(ex.Message));
            }
        });
    }

    // Saved verified-piece records are a hint, not a promise: they are only used if the files are exactly as we left them
    // (the fingerprint) and a few of the claimed pieces still hash correctly. Otherwise null, and everything is hashed.
    private async Task<Bitfield> TryResumeAsync()
    {
        if (_resume is null)
            return null;

        Bitfield saved = await _resume.LoadAsync(_torrent, _store.Fingerprint(), _cts.Token).ConfigureAwait(false);
        if (saved is null)
            return null;

        bool plausible = await PieceScanner.SpotCheckAsync(_torrent, _store, saved, _options.ResumeSpotChecks, _cts.Token).ConfigureAwait(false);
        return plausible ? saved : null;
    }

    private void VerifyAndStore(int piece, byte[] buffer, int length)
    {
        IActorRef self = Self;

        _ = Task.Run(async () =>
        {
            try
            {
                byte[] hash = SHA1.HashData(buffer.AsSpan(0, length));
                bool matches = _torrent.Pieces.Matches(piece, hash);

                if (matches)
                {
                    IoResult write = await _store.WriteAsync(
                        (long)piece * _torrent.PieceLength, buffer.AsMemory(0, length), _cts.Token).ConfigureAwait(false);

                    if (!write.Success)
                    {
                        self.Tell(new StorageFailed(write.Error));
                        return;
                    }
                }

                self.Tell(new PieceStored(piece, matches));
            }
            catch (OperationCanceledException)
            {
                // stopping
            }
            catch (Exception ex)
            {
                self.Tell(new StorageFailed(ex.Message));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        });
    }

    private void ServeBlock(PeerInfo peer, int piece, int begin, int length)
    {
        IActorRef self = Self;
        IActorRef target = peer.Ref;

        _ = Task.Run(async () =>
        {
            try
            {
                byte[] data = new byte[length];
                IoResult read = await _store.ReadAsync(
                    (long)piece * _torrent.PieceLength + begin, data, _cts.Token).ConfigureAwait(false);

                if (read.Success)
                    target.Tell(new Peers.ServeBlock(piece, begin, data));
                else
                    self.Tell(new StorageFailed(read.Error));
            }
            catch (OperationCanceledException)
            {
                // stopping
            }
            catch (Exception ex)
            {
                self.Tell(new StorageFailed(ex.Message));
            }
        });
    }
}

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Arivi.MetaInfo;
using Arivi.Peers;
using Arivi.Storage;
using Arivi.Trackers;
using Arivi.Wire;

namespace Arivi.Torrents;

/// <summary>
/// Runs one torrent: the host that connects the pure state machines (<see cref="TorrentFsm"/>, <see cref="PeerFsm"/>,
/// <see cref="TrackerFsm"/>) to the real world (storage, trackers, sockets).
/// <para>
/// All state lives on a single loop that reads one bounded event channel, so nothing needs a lock. Everything slow
/// (hashing, disk, network) runs on other tasks and reports back by posting an event. Because the channel is
/// bounded, a flood of peer traffic makes the peer read loops wait instead of growing memory.
/// </para>
/// <para>
/// The public members are safe to call from any thread. Failures never escape as exceptions: they end up in
/// <see cref="State"/>, <see cref="Error"/> and <see cref="Finished"/>.
/// </para>
/// </summary>
public sealed class TorrentSession : IAsyncDisposable
{
    // ---------------------------------------------------------------- events

    private abstract record SessionEvent;
    private sealed record ControlStart : SessionEvent;
    private sealed record ControlStop(TaskCompletionSource Done) : SessionEvent;
    private sealed record PeerAdded(IDuplexPipe Pipe, bool IsInitiator) : SessionEvent;
    private sealed record ConnectSucceeded(IDuplexPipe Pipe) : SessionEvent;
    private sealed record ConnectFailed : SessionEvent;
    private sealed record PeerSignal(int PeerId, PeerInput Input) : SessionEvent;
    private sealed record HashCheckDone(Bitfield Have) : SessionEvent;
    private sealed record PieceStoredEvent(int Piece, bool Ok) : SessionEvent;
    private sealed record BlockRead(int PeerId, int Piece, int Begin, ReadOnlyMemory<byte> Data) : SessionEvent;
    private sealed record StorageError(string Message) : SessionEvent;
    private sealed record AnnounceDone(AnnounceResponse Response) : SessionEvent;
    private sealed record TickEvent : SessionEvent;

    private sealed record PeerEntry(int Id, PeerFsm Fsm, PeerConnection Connection);

    // ---------------------------------------------------------------- state

    private readonly Torrent _torrent;
    private readonly IPieceStore _store;
    private readonly ITrackerClient _tracker;
    private readonly IPeerConnector _connector;
    private readonly SessionOptions _options;
    private readonly Random _random;
    private readonly byte[] _peerId;
    private readonly TorrentFsm _fsm;
    private readonly TrackerFsm _trackerFsm;
    private readonly TimeProvider _clock = TimeProvider.System;
    private readonly long _startTimestamp;

    private readonly Channel<SessionEvent> _events = Channel.CreateBounded<SessionEvent>(
        new BoundedChannelOptions(1024) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<int, PeerEntry> _peers = [];
    private readonly List<(IDuplexPipe Pipe, bool IsInitiator)> _waitingPeers = [];
    private readonly HashSet<IPEndPoint> _triedEndpoints = [];
    private readonly TaskCompletionSource<TorrentState> _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _loop;
    private readonly Task _ticker;

    private int _nextPeerId;
    private int _connecting;
    private int _disposed;

    // Snapshots for other threads, refreshed by the loop.
    private int _stateSnapshot;
    private int _peerCountSnapshot;
    private long _downloadedSnapshot;
    private long _uploadedSnapshot;
    private string _error;

    /// <param name="tracker">Null for no tracker (peers then come only from <see cref="AddPeer"/>).</param>
    /// <param name="connector">Null to never dial out.</param>
    public TorrentSession(
        Torrent torrent,
        IPieceStore store,
        ITrackerClient tracker = null,
        IPeerConnector connector = null,
        SessionOptions options = null)
    {
        _torrent = torrent;
        _store = store;
        _tracker = tracker;
        _connector = connector;
        _options = options ?? new SessionOptions();

        _random = _options.RandomSeed is { } seed ? new Random(seed) : new Random();
        _peerId = PeerIdGenerator.Create(_random);
        _fsm = new TorrentFsm(torrent, _options.Torrent, _random);
        _trackerFsm = new TrackerFsm(tracker is null ? [] : TrackerFsm.TiersFor(torrent, _random), _options.Tracker);
        _startTimestamp = _clock.GetTimestamp();

        _loop = Task.Run(RunAsync);
        _ticker = Task.Run(TickLoopAsync);
    }

    // ---------------------------------------------------------------- public API

    public TorrentState State => (TorrentState)Volatile.Read(ref _stateSnapshot);
    public int PeerCount => Volatile.Read(ref _peerCountSnapshot);
    public long Downloaded => Interlocked.Read(ref _downloadedSnapshot);
    public long Uploaded => Interlocked.Read(ref _uploadedSnapshot);
    public string Error => Volatile.Read(ref _error);

    /// <summary>
    /// Completes with <see cref="TorrentState.Seeding"/> once every piece is present, or with
    /// <see cref="TorrentState.Error"/> or <see cref="TorrentState.Stopped"/> if it ends first.
    /// </summary>
    public Task<TorrentState> Finished => _finished.Task;

    /// <summary>Starts the torrent: checks existing data, announces to trackers, and begins transferring.</summary>
    public void Start() => _events.Writer.TryWrite(new ControlStart());

    /// <summary>
    /// Hands over an established connection (an accepted one, or one dialled elsewhere). Peers added before the torrent is
    /// running wait until it is. Returns false if the session is shut down.
    /// </summary>
    public bool AddPeer(IDuplexPipe pipe, bool isInitiator) => _events.Writer.TryWrite(new PeerAdded(pipe, isInitiator));

    /// <summary>Disconnects everyone and tells the trackers we are leaving. The session stays usable for <see cref="Start"/>.</summary>
    public async Task StopAsync()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_events.Writer.TryWrite(new ControlStop(done)))
            await done.Task.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _cts.Cancel();
        _events.Writer.TryComplete();
        await _loop.ConfigureAwait(false);
        await _ticker.ConfigureAwait(false);
        _cts.Dispose();
    }

    // ---------------------------------------------------------------- loop

    // The biggest message this torrent can legitimately need: a block (peers may use up to 32 KiB) or a full bitfield, plus headers.
    // Anything larger is hostile or broken, and is rejected before it is buffered.
    private int MaxMessageLength => Math.Max(32 * 1024, (_torrent.PieceCount + 7) / 8) + 16;

    private long Now => (long)_clock.GetElapsedTime(_startTimestamp).TotalMilliseconds;

    private async Task RunAsync()
    {
        try
        {
            await foreach (SessionEvent e in _events.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                try
                {
                    Handle(e);
                }
                catch (Exception ex)
                {
                    // A bug in the handlers must not silently kill the loop; surface it and stop the torrent.
                    Volatile.Write(ref _error, "Internal error: " + ex);
                    SafeFeed(new StorageFailed("Internal error: " + ex.Message));
                }

                PublishSnapshots();
            }
        }
        catch (OperationCanceledException)
        {
            // disposing
        }
        finally
        {
            foreach (PeerEntry entry in _peers.Values)
                entry.Connection.Close();

            _finished.TrySetResult(_fsm.State);
        }
    }

    private async Task TickLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Max(1, _options.TickIntervalMs)));

        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
                _events.Writer.TryWrite(new TickEvent());
        }
        catch (OperationCanceledException)
        {
            // disposing
        }
    }

    private void Handle(SessionEvent e)
    {
        switch (e)
        {
            case ControlStart:
                Feed(new StartRequested());
                break;

            case ControlStop stop:
                Feed(new StopRequested());
                stop.Done.TrySetResult();
                break;

            case PeerAdded added:
                AdmitOrQueue(added.Pipe, added.IsInitiator);
                break;

            case ConnectSucceeded connected:
                _connecting--;
                AdmitOrQueue(connected.Pipe, isInitiator: true);
                break;

            case ConnectFailed:
                _connecting--;
                break;

            case PeerSignal signal:
                DeliverToPeer(signal.PeerId, signal.Input);
                break;

            case HashCheckDone done:
                Feed(new HashCheckFinished(done.Have));
                break;

            case PieceStoredEvent stored:
                Feed(new PieceStored(stored.Piece, stored.Ok));
                break;

            case BlockRead read:
                DeliverToPeer(read.PeerId, new ServeBlock(read.Piece, read.Begin, read.Data));
                break;

            case StorageError error:
                Feed(new StorageFailed(error.Message));
                break;

            case AnnounceDone announced:
                OnAnnounceDone(announced.Response);
                break;

            case TickEvent:
                OnTick();
                break;
        }
    }

    private void PublishSnapshots()
    {
        Volatile.Write(ref _stateSnapshot, (int)_fsm.State);
        Volatile.Write(ref _peerCountSnapshot, _peers.Count);
        Interlocked.Exchange(ref _downloadedSnapshot, _fsm.Downloaded);
        Interlocked.Exchange(ref _uploadedSnapshot, _fsm.Uploaded);

        if (_fsm.Error is not null)
            Volatile.Write(ref _error, _fsm.Error);
    }

    // ---------------------------------------------------------------- torrent machine

    private void Feed(TorrentEvent input)
    {
        TorrentState before = _fsm.State;

        var commands = new List<TorrentCommand>();
        _fsm.Handle(input, Now, commands);
        Execute(commands);

        OnStateChanged(before);
    }

    private void SafeFeed(TorrentEvent input)
    {
        try { Feed(input); }
        catch (Exception) { /* already reporting an internal error */ }
    }

    private void OnStateChanged(TorrentState before)
    {
        TorrentState after = _fsm.State;
        if (after == before)
            return;

        if (after is TorrentState.Downloading or TorrentState.Seeding)
            AdmitWaitingPeers();

        if (after is TorrentState.Seeding or TorrentState.Error or TorrentState.Stopped)
            _finished.TrySetResult(after);
    }

    private void OnTick()
    {
        long now = Now;

        foreach (PeerEntry entry in _peers.Values.ToArray())
        {
            var outputs = new List<PeerOutput>();
            entry.Fsm.Tick(now, outputs);
            ExecutePeerOutputs(entry, outputs);
        }

        var commands = new List<TorrentCommand>();
        _fsm.Tick(now, commands);
        Execute(commands);

        FeedTracker(null, tick: true);
    }

    private void Execute(List<TorrentCommand> commands)
    {
        foreach (TorrentCommand command in commands)
        {
            switch (command)
            {
                case BeginHashCheck:
                    RunBackground(HashCheckAsync, ex => new StorageError(ex.Message));
                    break;

                case VerifyAndStore verify:
                    RunBackground(ct => VerifyAndStoreAsync(verify, ct), ex => new StorageError(ex.Message));
                    break;

                case ServeBlockRequest serve:
                    RunBackground(ct => ReadBlockAsync(serve, ct), ex => new StorageError(ex.Message));
                    break;

                case SendToPeer send:
                    DeliverToPeer(send.PeerId, send.Input);
                    break;

                case NotifyTracker notify:
                    TrackerInput trackerInput = notify.Event switch
                    {
                        AnnounceEvent.Started => new TrackerStart(),
                        AnnounceEvent.Completed => new TrackerCompleted(),
                        AnnounceEvent.Stopped => new TrackerStop(),
                        _ => null,
                    };

                    if (trackerInput is not null)
                        FeedTracker(trackerInput, tick: false);
                    break;

                case ReportError report:
                    Volatile.Write(ref _error, report.Message);
                    break;
            }
        }
    }

    // ---------------------------------------------------------------- background work (never touches loop state)

    private async Task HashCheckAsync(CancellationToken cancellationToken)
    {
        Bitfield have = _store.IsNew
            ? new Bitfield(_torrent.PieceCount)
            : await PieceScanner.ScanAsync(_torrent, _store, cancellationToken).ConfigureAwait(false);

        await PostAsync(new HashCheckDone(have)).ConfigureAwait(false);
    }

    private async Task VerifyAndStoreAsync(VerifyAndStore command, CancellationToken cancellationToken)
    {
        try
        {
            byte[] hash = SHA1.HashData(command.Buffer.AsSpan(0, command.Length));
            bool matches = _torrent.Pieces.Matches(command.Piece, hash);

            if (matches)
            {
                IoResult write = await _store.WriteAsync(
                    (long)command.Piece * _torrent.PieceLength,
                    command.Buffer.AsMemory(0, command.Length),
                    cancellationToken).ConfigureAwait(false);

                if (!write.Success)
                {
                    await PostAsync(new StorageError(write.Error)).ConfigureAwait(false);
                    return;
                }
            }

            await PostAsync(new PieceStoredEvent(command.Piece, matches)).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(command.Buffer);
        }
    }

    private async Task ReadBlockAsync(ServeBlockRequest command, CancellationToken cancellationToken)
    {
        byte[] data = new byte[command.Length];
        IoResult read = await _store.ReadAsync(
            (long)command.Piece * _torrent.PieceLength + command.Begin, data, cancellationToken).ConfigureAwait(false);

        await PostAsync(read.Success
            ? new BlockRead(command.PeerId, command.Piece, command.Begin, data)
            : new StorageError(read.Error)).ConfigureAwait(false);
    }

    private void RunBackground(Func<CancellationToken, Task> work, Func<Exception, SessionEvent> onError)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await work(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // disposing
            }
            catch (Exception ex)
            {
                await PostAsync(onError(ex)).ConfigureAwait(false);
            }
        });
    }

    // From non-loop tasks: waits for room (backpressure) and quietly gives up once the session is shut down.
    private async ValueTask PostAsync(SessionEvent e)
    {
        try
        {
            await _events.Writer.WriteAsync(e, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ChannelClosedException or OperationCanceledException or ObjectDisposedException)
        {
            // shut down
        }
    }

    // ---------------------------------------------------------------- tracker

    private void FeedTracker(TrackerInput input, bool tick)
    {
        var commands = new List<TrackerCommand>();

        if (tick)
            _trackerFsm.Tick(Now, commands);
        else
            _trackerFsm.Handle(input, Now, commands);

        foreach (TrackerCommand command in commands)
        {
            if (command is not SendAnnounce announce)
                continue;

            var request = new AnnounceRequest(
                announce.Url, _torrent.InfoHash, _peerId, _options.ListenPort,
                _fsm.Uploaded, _fsm.Downloaded, _fsm.Left, announce.Event, _options.AnnounceNumWant);

            RunBackground(
                async ct => await PostAsync(new AnnounceDone(await _tracker.AnnounceAsync(request, ct).ConfigureAwait(false))).ConfigureAwait(false),
                ex => new AnnounceDone(AnnounceResponse.Failure(ex.Message)));
        }
    }

    private void OnAnnounceDone(AnnounceResponse response)
    {
        if (response.Success)
        {
            FeedTracker(new AnnounceSucceeded(response), tick: false);
            ConnectTo(response.Peers);
        }
        else
        {
            FeedTracker(new AnnounceFailed(response.Error), tick: false);
        }
    }

    private void ConnectTo(IReadOnlyList<IPEndPoint> endpoints)
    {
        if (_connector is null || _fsm.State is not (TorrentState.Downloading or TorrentState.Seeding))
            return;

        foreach (IPEndPoint endpoint in endpoints)
        {
            if (_peers.Count + _connecting + _waitingPeers.Count >= _options.MaxPeers)
                break;

            // Each endpoint is tried once per session; a refused peer is not retried on every announce.
            if (!_triedEndpoints.Add(endpoint))
                continue;

            _connecting++;
            RunBackground(
                async ct =>
                {
                    IDuplexPipe pipe = await _connector.ConnectAsync(endpoint, ct).ConfigureAwait(false);
                    await PostAsync(pipe is null ? new ConnectFailed() : new ConnectSucceeded(pipe)).ConfigureAwait(false);
                },
                _ => new ConnectFailed());
        }
    }

    // ---------------------------------------------------------------- peers

    private void AdmitOrQueue(IDuplexPipe pipe, bool isInitiator)
    {
        switch (_fsm.State)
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
        var fsm = new PeerFsm(_torrent, _peerId, isInitiator, _options.Peer, Now);
        var connection = new PeerConnection(pipe, input => PostAsync(new PeerSignal(id, input)), maxMessageLength: MaxMessageLength);
        _peers[id] = new PeerEntry(id, fsm, connection);

        Feed(new PeerJoined(id));
        DeliverToPeer(id, new SocketConnected());
        connection.Start();
    }

    private void DeliverToPeer(int peerId, PeerInput input)
    {
        if (!_peers.TryGetValue(peerId, out PeerEntry entry))
            return;

        var outputs = new List<PeerOutput>();
        entry.Fsm.Handle(input, Now, outputs);
        ExecutePeerOutputs(entry, outputs);
    }

    private void ExecutePeerOutputs(PeerEntry entry, List<PeerOutput> outputs)
    {
        foreach (PeerOutput output in outputs)
        {
            switch (output)
            {
                case SendHandshake:
                    if (!entry.Connection.TrySendHandshake(new Handshake(0, _torrent.InfoHash, _peerId)))
                        entry.Connection.Close();
                    break;

                case SendMessage send:
                    // A full outbox means the peer cannot keep up; drop it rather than buffer without limit.
                    if (!entry.Connection.TrySend(send.Message))
                        DeliverToPeer(entry.Id, new Disconnect("Outbox is full"));
                    break;

                case Close:
                    entry.Connection.Close();
                    break;

                case Notify notify:
                    Feed(new PeerNotified(entry.Id, notify.Notification));
                    if (notify.Notification is Closed)
                    {
                        _peers.Remove(entry.Id);
                        entry.Connection.Close();
                    }
                    break;
            }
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
}

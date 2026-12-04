using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Arivi.MetaInfo;
using Arivi.Wire;

namespace Arivi.Peers;

/// <summary>
/// One peer connection as an Akka FSM: Connecting → Handshaking → Active, then the actor stops and tells its owner.
/// <list type="bullet">
/// <item>Handshake deadline: the state timeouts of Connecting and Handshaking.</item>
/// <item>Active: a repeating "sweep" timer drives inactivity, request expiry and keep-alives. (A state timeout cannot
/// do this: Akka resets it on every message, including timer messages.)</item>
/// <item>Choke and interest are four independent flags, kept in <see cref="PeerData"/> rather than as states
/// (as states they would need 16 combinations).</item>
/// <item>Every way a connection ends (protocol violation, timeout, remote close, <see cref="Disconnect"/>) is one
/// <c>Stop()</c>; <see cref="OnTermination"/> closes the transport and reports <see cref="Closed"/> once.</item>
/// </list>
/// The actor never throws and does no blocking I/O: sends are non-blocking queue writes on the <see cref="IPeerWire"/>.
/// </summary>
public sealed class PeerFsm : FSM<PeerPhase, PeerData>
{
    private sealed record Sweep;

    private const int MaxRequestLength = 32 * 1024;

    private readonly int _peerId;
    private readonly IActorRef _owner;
    private readonly Torrent _torrent;
    private readonly byte[] _ourPeerId;
    private readonly bool _isInitiator;
    private readonly PeerTimeouts _timeouts;
    private readonly Func<TimeSpan> _clock;
    private readonly IPeerWire _wire;

    private readonly Dictionary<BlockRequest, TimeSpan> _outstanding = [];
    private TimeSpan _lastReceived;
    private TimeSpan _lastSent;
    private bool _sendFailed;

    /// <param name="peerId">Identifies this connection to the owner in every <see cref="PeerNotified"/>.</param>
    /// <param name="owner">Receives the notifications (the torrent actor).</param>
    /// <param name="isInitiator">True if we dialled out (we speak first); false for an inbound connection.</param>
    /// <param name="clock">A monotonic clock, injectable so tests control time.</param>
    /// <param name="wireFactory">Builds the transport, given this actor so it can deliver events to it.</param>
    public PeerFsm(
        int peerId,
        IActorRef owner,
        Torrent torrent,
        byte[] ourPeerId,
        bool isInitiator,
        PeerTimeouts timeouts,
        Func<TimeSpan> clock,
        Func<IActorRef, IPeerWire> wireFactory)
    {
        _peerId = peerId;
        _owner = owner;
        _torrent = torrent;
        _ourPeerId = ourPeerId;
        _isInitiator = isInitiator;
        _timeouts = timeouts;
        _clock = clock;
        _wire = wireFactory(Self);

        _lastReceived = _lastSent = clock();
        PeerPieces = new Bitfield(torrent.PieceCount);

        TimeSpan handshakeTimeout = TimeSpan.FromMilliseconds(timeouts.HandshakeMs);

        StartWith(PeerPhase.Connecting, new PeerData());
        When(PeerPhase.Connecting, OnConnecting, handshakeTimeout);
        When(PeerPhase.Handshaking, OnHandshaking, handshakeTimeout);
        When(PeerPhase.Active, OnActive);
        WhenUnhandled(OnUnhandled);

        OnTransition((_, to) =>
        {
            if (to == PeerPhase.Active)
                SetTimer("sweep", new Sweep(), TimeSpan.FromMilliseconds(timeouts.SweepMs), repeat: true);
        });

        OnTermination(OnStopped);
        Initialize();
    }

    /// <summary>Pieces the peer has told us about.</summary>
    public Bitfield PeerPieces { get; }

    /// <summary>The peer's id from its handshake; empty before that.</summary>
    public ReadOnlyMemory<byte> RemotePeerId { get; private set; }

    public int OutstandingRequests => _outstanding.Count;

    protected override void PreStart()
    {
        base.PreStart();
        _wire.Start();
    }

    // ---------------------------------------------------------------- Connecting / Handshaking

    private State<PeerPhase, PeerData> OnConnecting(Event<PeerData> e)
    {
        switch (e.FsmEvent)
        {
            case SocketConnected:
                // The side that dials speaks first; the listener waits to learn which torrent is meant.
                if (_isInitiator && !SendHandshake())
                    return Fail("Outbox is full", e.StateData);

                return GoTo(PeerPhase.Handshaking);

            case FSMBase.StateTimeout:
                return Fail("Handshake timed out", e.StateData);

            default:
                return null;
        }
    }

    private State<PeerPhase, PeerData> OnHandshaking(Event<PeerData> e)
    {
        switch (e.FsmEvent)
        {
            case HandshakeReceived received:
                Handshake remote = received.Handshake;

                if (remote.InfoHash != _torrent.InfoHash)
                    return Fail("Peer is on a different torrent", e.StateData);

                if (remote.PeerId.Span.SequenceEqual(_ourPeerId))
                    return Fail("Connected to ourselves", e.StateData);

                if (!_isInitiator && !SendHandshake())
                    return Fail("Outbox is full", e.StateData);

                RemotePeerId = remote.PeerId;
                _lastReceived = _clock();
                _wire.Acknowledge();
                Notify(new HandshakeCompleted(remote));
                return GoTo(PeerPhase.Active);

            case MessageReceived:
                return Fail("Message received before the handshake", e.StateData);

            case FSMBase.StateTimeout:
                return Fail("Handshake timed out", e.StateData);

            default:
                return null;
        }
    }

    private bool SendHandshake()
    {
        _lastSent = _clock();
        return _wire.TrySendHandshake(new Handshake(0, _torrent.InfoHash, _ourPeerId));
    }

    // ---------------------------------------------------------------- Active

    private State<PeerPhase, PeerData> OnActive(Event<PeerData> e)
    {
        PeerData data = e.StateData;

        State<PeerPhase, PeerData> next = e.FsmEvent switch
        {
            MessageReceived received => OnMessage(received.Message, data),
            Sweep => OnSweep(data),

            RequestBlocks request => OnRequestBlocks(request, data),

            SetChoking choking when choking.Choking != data.AmChoking =>
                Sent(choking.Choking ? WireMessage.Choke : WireMessage.Unchoke, data with { AmChoking = choking.Choking }),

            SetInterested interested when interested.Interested != data.AmInterested =>
                Sent(interested.Interested ? WireMessage.Interested : WireMessage.NotInterested, data with { AmInterested = interested.Interested }),

            AnnounceHave have => Sent(WireMessage.Have(have.Piece), data),
            SendBitfield bitfield => Sent(WireMessage.Bitfield(bitfield.Pieces.ToWire()), data),
            ServeBlock serve when !data.AmChoking => Sent(WireMessage.Piece(serve.Piece, serve.Begin, serve.Data), data),

            _ => null,
        };

        // A full outbox means the peer cannot keep up: drop it rather than buffer without limit.
        if (!_sendFailed)
            return next;

        _sendFailed = false;
        return Fail("Outbox is full", data);
    }

    private State<PeerPhase, PeerData> OnMessage(WireMessage message, PeerData data)
    {
        _wire.Acknowledge();
        _lastReceived = _clock();

        bool first = !data.MessageSeen;
        data = data with { MessageSeen = true };

        switch (message.Kind)
        {
            case MessageKind.Choke:
                data = data with { PeerChoking = true };

                // The peer discards our pending requests when it chokes us.
                if (_outstanding.Count > 0)
                {
                    var dropped = _outstanding.Keys.ToList();
                    _outstanding.Clear();
                    Notify(new RequestsDropped(dropped));
                }

                Notify(new ChokedUs());
                return Stay().Using(data);

            case MessageKind.Unchoke:
                Notify(new UnchokedUs());
                return Stay().Using(data with { PeerChoking = false });

            case MessageKind.Interested:
                Notify(new PeerInterestChanged(true));
                return Stay().Using(data with { PeerInterested = true });

            case MessageKind.NotInterested:
                Notify(new PeerInterestChanged(false));
                return Stay().Using(data with { PeerInterested = false });

            case MessageKind.Have:
                if ((uint)message.Index >= (uint)_torrent.PieceCount)
                    return Fail("Have names a piece that does not exist", data);

                if (PeerPieces.Set(message.Index))
                    Notify(new HaveReceived(message.Index));

                return Stay().Using(data);

            case MessageKind.Bitfield:
                if (!first || !Bitfield.TryFromWire(message.Payload.Span, _torrent.PieceCount, out Bitfield bitfield))
                    return Fail("Invalid or misplaced Bitfield", data);

                for (int piece = 0; piece < bitfield.Length; piece++)
                {
                    if (bitfield.Get(piece))
                        PeerPieces.Set(piece);
                }

                Notify(new BitfieldReceived(bitfield.Clone()));
                return Stay().Using(data);

            case MessageKind.Request:
                if (!IsValidRequest(message))
                    return Fail("Invalid block request", data);

                // A request that crosses our choke is ignored, not an error.
                if (!data.AmChoking)
                    Notify(new BlockRequested(message.Index, message.Begin, message.Length));

                return Stay().Using(data);

            case MessageKind.Piece:
                // Only blocks we actually asked for are accepted; anything else is dropped silently.
                if (_outstanding.Remove(new BlockRequest(message.Index, message.Begin, message.Payload.Length)))
                    Notify(new BlockReceived(message.Index, message.Begin, message.Payload));

                return Stay().Using(data);

            // KeepAlive, Cancel (we answer immediately, so there is nothing to cancel), Port and extensions: nothing to do.
            default:
                return Stay().Using(data);
        }
    }

    private bool IsValidRequest(WireMessage message) =>
        (uint)message.Index < (uint)_torrent.PieceCount &&
        message.Begin >= 0 &&
        message.Length is > 0 and <= MaxRequestLength &&
        (long)message.Begin + message.Length <= _torrent.GetPieceSize(message.Index);

    private State<PeerPhase, PeerData> OnRequestBlocks(RequestBlocks request, PeerData data)
    {
        if (data.PeerChoking)
        {
            // Cannot be answered; hand the blocks straight back.
            Notify(new RequestsDropped(request.Blocks));
            return Stay();
        }

        TimeSpan now = _clock();
        foreach (BlockRequest block in request.Blocks)
        {
            if (_outstanding.TryAdd(block, now))
                Send(WireMessage.Request(block.Piece, block.Begin, block.Length));
        }

        return Stay();
    }

    private State<PeerPhase, PeerData> OnSweep(PeerData data)
    {
        TimeSpan now = _clock();

        if (now - _lastReceived >= TimeSpan.FromMilliseconds(_timeouts.InactivityMs))
            return Fail("Peer was silent for too long", data);

        List<BlockRequest> expired = null;
        foreach (KeyValuePair<BlockRequest, TimeSpan> entry in _outstanding)
        {
            if (now - entry.Value >= TimeSpan.FromMilliseconds(_timeouts.RequestMs))
                (expired ??= []).Add(entry.Key);
        }

        if (expired is not null)
        {
            foreach (BlockRequest block in expired)
                _outstanding.Remove(block);

            Notify(new RequestsDropped(expired));
        }

        if (now - _lastSent >= TimeSpan.FromMilliseconds(_timeouts.KeepAliveMs))
            Send(WireMessage.KeepAlive);

        return Stay();
    }

    // ---------------------------------------------------------------- anything else

    private State<PeerPhase, PeerData> OnUnhandled(Event<PeerData> e)
    {
        switch (e.FsmEvent)
        {
            case ConnectionClosed closed:
                return Stop().Using(e.StateData with { CloseReason = closed.Reason });

            case Disconnect disconnect:
                return Stop().Using(e.StateData with { CloseReason = disconnect.Reason });

            case HandshakeReceived:
                return Fail("Unexpected handshake", e.StateData);

            default:
                return Stay();   // a command that does not apply right now (for example, to an already-choked peer)
        }
    }

    private void OnStopped(StopEvent<PeerPhase, PeerData> stop)
    {
        string reason = stop.StateData?.CloseReason ?? "Peer actor stopped";

        _wire.Close();
        Notify(new Closed(reason));
    }

    // ---------------------------------------------------------------- helpers

    private State<PeerPhase, PeerData> Fail(string reason, PeerData data) =>
        Stop().Using(data with { CloseReason = reason });

    private State<PeerPhase, PeerData> Sent(WireMessage message, PeerData data)
    {
        Send(message);
        return Stay().Using(data);
    }

    private void Send(WireMessage message)
    {
        _lastSent = _clock();
        if (!_wire.TrySend(message))
            _sendFailed = true;
    }

    private void Notify(PeerNotification notification) => _owner.Tell(new PeerNotified(_peerId, notification));
}

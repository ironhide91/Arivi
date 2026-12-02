using System;
using System.Collections.Generic;
using Arivi.MetaInfo;
using Arivi.Wire;

namespace Arivi.Peers;

/// <summary>
/// The state machine for one peer connection: Connecting → Handshaking → Active → Closed.
/// It is pure: it does no I/O, owns no timers and never throws. Feed it events (<see cref="Handle"/>) and the clock
/// (<see cref="Tick"/>); it appends what should happen to an output list. That makes every rule testable without sockets,
/// and an Akka FSM (or any other host) only needs to forward messages in and execute the outputs.
/// <para>
/// Choke and interest are four independent flags, kept as data rather than states
/// (modelling them as states would need 16 combinations).
/// </para>
/// </summary>
public sealed class PeerFsm
{
    private const int MaxRequestLength = 32 * 1024;

    private readonly Torrent _torrent;
    private readonly ReadOnlyMemory<byte> _ourPeerId;
    private readonly bool _isInitiator;
    private readonly PeerTimeouts _timeouts;
    private readonly Dictionary<BlockRequest, long> _outstanding = [];

    private long _now;
    private long _handshakeDeadline;
    private long _lastReceived;
    private long _lastSent;
    private bool _messageSeen;

    public PeerFsm(Torrent torrent, ReadOnlyMemory<byte> ourPeerId, bool isInitiator, PeerTimeouts timeouts, long nowMs)
    {
        _torrent = torrent;
        _ourPeerId = ourPeerId;
        _isInitiator = isInitiator;
        _timeouts = timeouts;

        _now = _lastReceived = _lastSent = nowMs;
        _handshakeDeadline = nowMs + timeouts.HandshakeMs;
        PeerPieces = new Bitfield(torrent.PieceCount);
    }

    public PeerPhase Phase { get; private set; } = PeerPhase.Connecting;

    // BEP 3: connections start choked and not interested, in both directions.
    public bool AmChoking { get; private set; } = true;
    public bool AmInterested { get; private set; }
    public bool PeerChoking { get; private set; } = true;
    public bool PeerInterested { get; private set; }

    /// <summary>Pieces the peer has told us about.</summary>
    public Bitfield PeerPieces { get; }

    /// <summary>The peer's id from its handshake; empty before that.</summary>
    public ReadOnlyMemory<byte> RemotePeerId { get; private set; }

    public int OutstandingRequests => _outstanding.Count;

    // ---------------------------------------------------------------- input

    public void Handle(PeerInput input, long nowMs, List<PeerOutput> output)
    {
        _now = nowMs;

        if (Phase == PeerPhase.Closed)
            return;

        switch (input)
        {
            case SocketConnected:
                if (Phase == PeerPhase.Connecting)
                {
                    Phase = PeerPhase.Handshaking;
                    _handshakeDeadline = _now + _timeouts.HandshakeMs;

                    // The side that dials speaks first; the listener waits to learn which torrent is meant.
                    if (_isInitiator)
                        SendOurHandshake(output);
                }
                break;

            case HandshakeReceived received:
                OnHandshake(received.Handshake, output);
                break;

            case MessageReceived received:
                if (Phase == PeerPhase.Active)
                    OnMessage(received.Message, output);
                else
                    Fail("Message received before the handshake", output);
                break;

            case ConnectionClosed closed:
                Phase = PeerPhase.Closed;
                output.Add(new Notify(new Closed(closed.Reason)));
                break;

            case Disconnect disconnect:
                Fail(disconnect.Reason, output);
                break;

            default:
                if (Phase == PeerPhase.Active)
                    OnCommand(input, output);
                break;
        }
    }

    /// <summary>Advances the clock: handshake deadline, inactivity, request timeouts, keep-alives.</summary>
    public void Tick(long nowMs, List<PeerOutput> output)
    {
        _now = nowMs;

        switch (Phase)
        {
            case PeerPhase.Connecting:
            case PeerPhase.Handshaking:
                if (_now >= _handshakeDeadline)
                    Fail("Handshake timed out", output);
                break;

            case PeerPhase.Active:
                if (_now - _lastReceived >= _timeouts.InactivityMs)
                {
                    Fail("Peer was silent for too long", output);
                    return;
                }

                DropExpiredRequests(output);

                if (_now - _lastSent >= _timeouts.KeepAliveMs)
                    Send(WireMessage.KeepAlive, output);
                break;
        }
    }

    // ---------------------------------------------------------------- handshake

    private void OnHandshake(Handshake remote, List<PeerOutput> output)
    {
        if (Phase != PeerPhase.Handshaking)
        {
            Fail("Unexpected handshake", output);
            return;
        }

        if (remote.InfoHash != _torrent.InfoHash)
        {
            Fail("Peer is on a different torrent", output);
            return;
        }

        if (remote.PeerId.Span.SequenceEqual(_ourPeerId.Span))
        {
            Fail("Connected to ourselves", output);
            return;
        }

        if (!_isInitiator)
            SendOurHandshake(output);

        RemotePeerId = remote.PeerId;
        Phase = PeerPhase.Active;
        _lastReceived = _now;
        output.Add(new Notify(new HandshakeCompleted(remote)));
    }

    private void SendOurHandshake(List<PeerOutput> output)
    {
        output.Add(new SendHandshake());
        _lastSent = _now;
    }

    // ---------------------------------------------------------------- messages from the peer

    private void OnMessage(WireMessage message, List<PeerOutput> output)
    {
        _lastReceived = _now;
        bool first = !_messageSeen;
        _messageSeen = true;

        switch (message.Kind)
        {
            case MessageKind.Choke:
                PeerChoking = true;

                // The peer discards our pending requests when it chokes us.
                if (_outstanding.Count > 0)
                {
                    var dropped = new List<BlockRequest>(_outstanding.Keys);
                    _outstanding.Clear();
                    output.Add(new Notify(new RequestsDropped(dropped)));
                }

                output.Add(new Notify(new ChokedUs()));
                break;

            case MessageKind.Unchoke:
                PeerChoking = false;
                output.Add(new Notify(new UnchokedUs()));
                break;

            case MessageKind.Interested:
                PeerInterested = true;
                output.Add(new Notify(new PeerInterestChanged(true)));
                break;

            case MessageKind.NotInterested:
                PeerInterested = false;
                output.Add(new Notify(new PeerInterestChanged(false)));
                break;

            case MessageKind.Have:
                if ((uint)message.Index >= (uint)_torrent.PieceCount)
                {
                    Fail("Have names a piece that does not exist", output);
                    return;
                }

                if (PeerPieces.Set(message.Index))
                    output.Add(new Notify(new HaveReceived(message.Index)));
                break;

            case MessageKind.Bitfield:
                if (!first || !Bitfield.TryFromWire(message.Payload.Span, _torrent.PieceCount, out Bitfield bitfield))
                {
                    Fail("Invalid or misplaced Bitfield", output);
                    return;
                }

                for (int piece = 0; piece < bitfield.Length; piece++)
                {
                    if (bitfield.Get(piece))
                        PeerPieces.Set(piece);
                }

                output.Add(new Notify(new BitfieldReceived(bitfield.Clone())));
                break;

            case MessageKind.Request:
                if (!IsValidRequest(message))
                {
                    Fail("Invalid block request", output);
                    return;
                }

                // A request that crosses our choke is ignored, not an error.
                if (!AmChoking)
                    output.Add(new Notify(new BlockRequested(message.Index, message.Begin, message.Length)));
                break;

            case MessageKind.Piece:
                // Only blocks we actually asked for are accepted; anything else is dropped silently.
                if (_outstanding.Remove(new BlockRequest(message.Index, message.Begin, message.Payload.Length)))
                    output.Add(new Notify(new BlockReceived(message.Index, message.Begin, message.Payload)));
                break;

            // KeepAlive, Cancel (we answer immediately, so there is nothing to cancel), Port and extensions: nothing to do.
        }
    }

    private bool IsValidRequest(WireMessage message) =>
        (uint)message.Index < (uint)_torrent.PieceCount &&
        message.Begin >= 0 &&
        message.Length is > 0 and <= MaxRequestLength &&
        (long)message.Begin + message.Length <= _torrent.GetPieceSize(message.Index);

    // ---------------------------------------------------------------- commands from the torrent

    private void OnCommand(PeerInput command, List<PeerOutput> output)
    {
        switch (command)
        {
            case RequestBlocks request:
                if (PeerChoking)
                {
                    // Cannot be answered; hand the blocks straight back.
                    output.Add(new Notify(new RequestsDropped(request.Blocks)));
                    break;
                }

                foreach (BlockRequest block in request.Blocks)
                {
                    if (_outstanding.TryAdd(block, _now))
                        Send(WireMessage.Request(block.Piece, block.Begin, block.Length), output);
                }
                break;

            case SetChoking choking when choking.Choking != AmChoking:
                AmChoking = choking.Choking;
                Send(AmChoking ? WireMessage.Choke : WireMessage.Unchoke, output);
                break;

            case SetInterested interested when interested.Interested != AmInterested:
                AmInterested = interested.Interested;
                Send(AmInterested ? WireMessage.Interested : WireMessage.NotInterested, output);
                break;

            case AnnounceHave have:
                Send(WireMessage.Have(have.Piece), output);
                break;

            case SendBitfield bitfield:
                Send(WireMessage.Bitfield(bitfield.Pieces.ToWire()), output);
                break;

            case ServeBlock serve when !AmChoking:
                Send(WireMessage.Piece(serve.Piece, serve.Begin, serve.Data), output);
                break;
        }
    }

    // ---------------------------------------------------------------- helpers

    private void DropExpiredRequests(List<PeerOutput> output)
    {
        List<BlockRequest> expired = null;

        foreach (KeyValuePair<BlockRequest, long> entry in _outstanding)
        {
            if (_now - entry.Value >= _timeouts.RequestMs)
                (expired ??= []).Add(entry.Key);
        }

        if (expired is null)
            return;

        foreach (BlockRequest block in expired)
            _outstanding.Remove(block);

        output.Add(new Notify(new RequestsDropped(expired)));
    }

    private void Send(WireMessage message, List<PeerOutput> output)
    {
        output.Add(new SendMessage(message));
        _lastSent = _now;
    }

    private void Fail(string reason, List<PeerOutput> output)
    {
        Phase = PeerPhase.Closed;
        output.Add(new Close(reason));
        output.Add(new Notify(new Closed(reason)));
    }
}

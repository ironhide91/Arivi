using System;
using System.Collections.Generic;
using Arivi.Wire;

namespace Arivi.Peers;

// ------------------------------------------------------------------ input: what a PeerFsm is told

/// <summary>Everything a <see cref="PeerFsm"/> can be told: connection events and commands from the torrent.</summary>
public abstract record PeerInput;

/// <summary>The transport is up.</summary>
public sealed record SocketConnected : PeerInput;

public sealed record HandshakeReceived(Handshake Handshake) : PeerInput;

public sealed record MessageReceived(WireMessage Message) : PeerInput;

/// <summary>The transport ended (remote closed, I/O error, or we closed it).</summary>
public sealed record ConnectionClosed(string Reason) : PeerInput;

// Commands from the torrent:
public sealed record RequestBlocks(IReadOnlyList<BlockRequest> Blocks) : PeerInput;
public sealed record SetChoking(bool Choking) : PeerInput;
public sealed record SetInterested(bool Interested) : PeerInput;
public sealed record AnnounceHave(int Piece) : PeerInput;
public sealed record SendBitfield(Bitfield Pieces) : PeerInput;
public sealed record ServeBlock(int Piece, int Begin, ReadOnlyMemory<byte> Data) : PeerInput;
public sealed record Disconnect(string Reason) : PeerInput;

// ------------------------------------------------------------------ output: what a PeerFsm asks for

/// <summary>What a <see cref="PeerFsm"/> wants done. The caller performs these in order.</summary>
public abstract record PeerOutput;

/// <summary>Send our handshake (the caller knows the info-hash and our peer id).</summary>
public sealed record SendHandshake : PeerOutput;

public sealed record SendMessage(WireMessage Message) : PeerOutput;

/// <summary>Tear the transport down.</summary>
public sealed record Close(string Reason) : PeerOutput;

/// <summary>Tell the torrent something happened on this connection.</summary>
public sealed record Notify(PeerNotification Notification) : PeerOutput;

// ------------------------------------------------------------------ notifications to the torrent

public abstract record PeerNotification;

public sealed record HandshakeCompleted(Handshake Remote) : PeerNotification;

/// <summary>The peer's complete piece set. The bitfield is a private copy.</summary>
public sealed record BitfieldReceived(Bitfield Pieces) : PeerNotification;

public sealed record HaveReceived(int Piece) : PeerNotification;
public sealed record ChokedUs : PeerNotification;
public sealed record UnchokedUs : PeerNotification;
public sealed record PeerInterestChanged(bool Interested) : PeerNotification;

/// <summary>A block we asked for arrived.</summary>
public sealed record BlockReceived(int Piece, int Begin, ReadOnlyMemory<byte> Data) : PeerNotification;

/// <summary>The peer asks us for a block (only raised while we are not choking it).</summary>
public sealed record BlockRequested(int Piece, int Begin, int Length) : PeerNotification;

/// <summary>Requests that will not be answered (timed out, peer choked us, or could not be sent): give the blocks back.</summary>
public sealed record RequestsDropped(IReadOnlyList<BlockRequest> Blocks) : PeerNotification;

/// <summary>The connection is finished. Always the last notification for a peer.</summary>
public sealed record Closed(string Reason) : PeerNotification;

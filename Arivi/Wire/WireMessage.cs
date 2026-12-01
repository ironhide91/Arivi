using System;

namespace Arivi.Wire;

/// <summary>
/// One peer-wire message. Which fields are meaningful depends on <see cref="Kind"/>:
/// <list type="bullet">
/// <item>Have: <see cref="Index"/> is the piece index.</item>
/// <item>Request, Cancel: <see cref="Index"/>, <see cref="Begin"/> and <see cref="Length"/> describe the block.</item>
/// <item>Piece: <see cref="Index"/>, <see cref="Begin"/>, and the block bytes in <see cref="Payload"/> (<see cref="Length"/> equals their size).</item>
/// <item>Bitfield: <see cref="Payload"/> is the raw bit array, high bit of the first byte = piece 0.</item>
/// <item>Port: <see cref="Index"/> holds the DHT port.</item>
/// <item>Unknown: <see cref="Index"/> holds the raw message id and <see cref="Payload"/> the body.</item>
/// </list>
/// The decoder only checks structure (sizes and ranges that fit an int). Whether an index is within the
/// torrent, or a block length is acceptable, is for the caller to validate against the torrent.
/// Decoded payloads are copies, so they stay valid after the input buffer is advanced.
/// </summary>
public readonly record struct WireMessage(
    MessageKind Kind,
    int Index = 0,
    int Begin = 0,
    int Length = 0,
    ReadOnlyMemory<byte> Payload = default)
{
    public static WireMessage KeepAlive => new(MessageKind.KeepAlive);
    public static WireMessage Choke => new(MessageKind.Choke);
    public static WireMessage Unchoke => new(MessageKind.Unchoke);
    public static WireMessage Interested => new(MessageKind.Interested);
    public static WireMessage NotInterested => new(MessageKind.NotInterested);

    public static WireMessage Have(int pieceIndex) => new(MessageKind.Have, pieceIndex);

    public static WireMessage Bitfield(ReadOnlyMemory<byte> bits) => new(MessageKind.Bitfield, Payload: bits);

    public static WireMessage Request(int pieceIndex, int begin, int length) =>
        new(MessageKind.Request, pieceIndex, begin, length);

    public static WireMessage Cancel(int pieceIndex, int begin, int length) =>
        new(MessageKind.Cancel, pieceIndex, begin, length);

    public static WireMessage Piece(int pieceIndex, int begin, ReadOnlyMemory<byte> block) =>
        new(MessageKind.Piece, pieceIndex, begin, block.Length, block);

    public static WireMessage Port(ushort port) => new(MessageKind.Port, port);
}

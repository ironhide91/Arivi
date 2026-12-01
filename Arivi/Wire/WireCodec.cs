using System;
using System.Buffers;
using System.Buffers.Binary;
using Arivi.MetaInfo;

namespace Arivi.Wire;

/// <summary>
/// Pure, synchronous encoder/decoder for the peer wire protocol. No sockets, tasks or actors:
/// it works on <see cref="ReadOnlySequence{T}"/> (what a PipeReader hands you) and spans, which makes it
/// trivial to unit test and to fuzz. It never throws: malformed input is reported through
/// <see cref="DecodeStatus.Error"/> and an error message.
/// </summary>
public static class WireCodec
{
    /// <summary>
    /// Default cap on a message's declared length (1 MiB). A Piece message is about 16 KiB, and a Bitfield for
    /// a torrent of 8 million pieces fits; anything larger is hostile or corrupt and is rejected before buffering.
    /// </summary>
    public const int DefaultMaxMessageLength = 1 << 20;

    private const int LengthPrefixSize = 4;
    private const int RequestPayloadSize = 12;   // index, begin, length
    private const int PieceHeaderSize = 8;       // index, begin
    private const int MaxFixedHeader = 12;

    private static ReadOnlySpan<byte> ProtocolName => "BitTorrent protocol"u8;

    // ---------------------------------------------------------------- handshake

    /// <summary>
    /// Decodes the handshake from the start of <paramref name="buffer"/>. On <see cref="DecodeStatus.Decoded"/>,
    /// <paramref name="buffer"/> is advanced past it. Garbage is rejected as soon as the first bytes arrive,
    /// without waiting for all 68.
    /// </summary>
    public static DecodeStatus TryDecodeHandshake(
        ref ReadOnlySequence<byte> buffer,
        out Handshake handshake,
        out string error)
    {
        handshake = default;
        error = null;

        if (buffer.IsEmpty)
            return DecodeStatus.NeedMoreData;

        int available = (int)Math.Min(buffer.Length, Handshake.Length);
        Span<byte> raw = stackalloc byte[Handshake.Length];
        buffer.Slice(0, available).CopyTo(raw);

        if (raw[0] != ProtocolName.Length)
        {
            error = "Handshake does not start with the protocol name length";
            return DecodeStatus.Error;
        }

        int checkedNameBytes = Math.Min(available - 1, ProtocolName.Length);
        if (!raw.Slice(1, checkedNameBytes).SequenceEqual(ProtocolName[..checkedNameBytes]))
        {
            error = "Not the BitTorrent protocol";
            return DecodeStatus.Error;
        }

        if (available < Handshake.Length)
            return DecodeStatus.NeedMoreData;

        ulong reserved = BinaryPrimitives.ReadUInt64BigEndian(raw.Slice(20, 8));
        InfoHash.TryCreate(raw.Slice(28, InfoHash.Length), out InfoHash infoHash); // length is fixed, cannot fail
        byte[] peerId = raw.Slice(48, Handshake.PeerIdLength).ToArray();

        handshake = new Handshake(reserved, infoHash, peerId);
        buffer = buffer.Slice(Handshake.Length);
        return DecodeStatus.Decoded;
    }

    /// <summary>Writes the 68-byte handshake. False if the destination is too small or the info-hash/peer id has the wrong length.</summary>
    public static bool TryEncodeHandshake(in Handshake handshake, Span<byte> destination, out int written)
    {
        written = 0;

        if (destination.Length < Handshake.Length ||
            handshake.PeerId.Length != Handshake.PeerIdLength ||
            handshake.InfoHash.Bytes.Length != InfoHash.Length)
            return false;

        destination[0] = (byte)ProtocolName.Length;
        ProtocolName.CopyTo(destination[1..]);
        BinaryPrimitives.WriteUInt64BigEndian(destination.Slice(20, 8), handshake.Reserved);
        handshake.InfoHash.Bytes.Span.CopyTo(destination.Slice(28));
        handshake.PeerId.Span.CopyTo(destination.Slice(48));

        written = Handshake.Length;
        return true;
    }

    // ---------------------------------------------------------------- decode

    /// <summary>
    /// Decodes one length-prefixed message from the start of <paramref name="buffer"/>.
    /// On <see cref="DecodeStatus.Decoded"/>, <paramref name="buffer"/> is advanced past the message; otherwise it is unchanged.
    /// Call in a loop until it returns NeedMoreData, then advance the PipeReader to the buffer's start.
    /// </summary>
    public static DecodeStatus TryDecode(
        ref ReadOnlySequence<byte> buffer,
        out WireMessage message,
        out string error,
        int maxMessageLength = DefaultMaxMessageLength)
    {
        message = default;
        error = null;

        if (buffer.Length < LengthPrefixSize)
            return DecodeStatus.NeedMoreData;

        Span<byte> prefix = stackalloc byte[LengthPrefixSize];
        buffer.Slice(0, LengthPrefixSize).CopyTo(prefix);
        uint length = BinaryPrimitives.ReadUInt32BigEndian(prefix);

        // Checked before waiting for the body, so a hostile length can never make us buffer gigabytes.
        if (maxMessageLength < 0 || length > (uint)maxMessageLength)
        {
            error = "Message length exceeds the limit";
            return DecodeStatus.Error;
        }

        if (buffer.Length - LengthPrefixSize < length)
            return DecodeStatus.NeedMoreData;

        if (length == 0)
        {
            message = WireMessage.KeepAlive;
            buffer = buffer.Slice(LengthPrefixSize);
            return DecodeStatus.Decoded;
        }

        ReadOnlySequence<byte> body = buffer.Slice(LengthPrefixSize, length);

        Span<byte> idByte = stackalloc byte[1];
        body.Slice(0, 1).CopyTo(idByte);

        if (!TryDecodeBody(idByte[0], body.Slice(1), out message, out error))
            return DecodeStatus.Error;

        buffer = buffer.Slice(LengthPrefixSize + (long)length);
        return DecodeStatus.Decoded;
    }

    private static bool TryDecodeBody(byte id, ReadOnlySequence<byte> payload, out WireMessage message, out string error)
    {
        message = default;
        error = null;

        long size = payload.Length;
        Span<byte> fields = stackalloc byte[MaxFixedHeader];

        switch ((MessageKind)id)
        {
            case MessageKind.Choke:
            case MessageKind.Unchoke:
            case MessageKind.Interested:
            case MessageKind.NotInterested:
                if (size != 0)
                    return Fail("Message must have no payload", out error);

                message = new WireMessage((MessageKind)id);
                return true;

            case MessageKind.Have:
                if (size != 4)
                    return Fail("Have must carry exactly one piece index", out error);

                payload.CopyTo(fields);
                if (!TryReadInt32(fields, 0, out int haveIndex))
                    return Fail("Piece index is out of range", out error);

                message = WireMessage.Have(haveIndex);
                return true;

            case MessageKind.Bitfield:
                message = WireMessage.Bitfield(payload.ToArray());
                return true;

            case MessageKind.Request:
            case MessageKind.Cancel:
                if (size != RequestPayloadSize)
                    return Fail("Request/Cancel must carry index, begin and length", out error);

                payload.CopyTo(fields);
                if (!TryReadInt32(fields, 0, out int index) ||
                    !TryReadInt32(fields, 4, out int begin) ||
                    !TryReadInt32(fields, 8, out int blockLength))
                    return Fail("Block coordinates are out of range", out error);

                message = (MessageKind)id == MessageKind.Request
                    ? WireMessage.Request(index, begin, blockLength)
                    : WireMessage.Cancel(index, begin, blockLength);
                return true;

            case MessageKind.Piece:
                if (size < PieceHeaderSize)
                    return Fail("Piece is too short for its header", out error);

                payload.Slice(0, PieceHeaderSize).CopyTo(fields);
                if (!TryReadInt32(fields, 0, out int pieceIndex) ||
                    !TryReadInt32(fields, 4, out int pieceBegin))
                    return Fail("Block coordinates are out of range", out error);

                // The block is copied so it outlives the pipe buffer. Swap for a pooled buffer if profiling shows churn.
                message = WireMessage.Piece(pieceIndex, pieceBegin, payload.Slice(PieceHeaderSize).ToArray());
                return true;

            case MessageKind.Port:
                if (size != 2)
                    return Fail("Port must carry exactly two bytes", out error);

                payload.CopyTo(fields);
                message = WireMessage.Port(BinaryPrimitives.ReadUInt16BigEndian(fields));
                return true;

            default:
                // Extension messages (BEP 10 uses id 20) and anything newer: hand it up so the caller can ignore it.
                message = new WireMessage(MessageKind.Unknown, Index: id, Payload: payload.ToArray());
                return true;
        }
    }

    // Values are unsigned 32-bit on the wire; anything above int.MaxValue cannot be a valid index or offset here.
    private static bool TryReadInt32(ReadOnlySpan<byte> source, int offset, out int value)
    {
        uint raw = BinaryPrimitives.ReadUInt32BigEndian(source[offset..]);
        value = (int)raw;
        return raw <= int.MaxValue;
    }

    private static bool Fail(string message, out string error)
    {
        error = message;
        return false;
    }

    // ---------------------------------------------------------------- encode

    /// <summary>
    /// Number of bytes <paramref name="message"/> occupies on the wire including its length prefix,
    /// or -1 if it cannot be encoded (negative values, a port above 65535, or an Unknown kind).
    /// </summary>
    public static int GetEncodedLength(in WireMessage message)
    {
        const int maxPayload = int.MaxValue - 13;
        int payload = message.Payload.Length;

        switch (message.Kind)
        {
            case MessageKind.KeepAlive:
                return LengthPrefixSize;

            case MessageKind.Choke:
            case MessageKind.Unchoke:
            case MessageKind.Interested:
            case MessageKind.NotInterested:
                return LengthPrefixSize + 1;

            case MessageKind.Have:
                return message.Index >= 0 ? LengthPrefixSize + 1 + 4 : -1;

            case MessageKind.Bitfield:
                return payload <= maxPayload ? LengthPrefixSize + 1 + payload : -1;

            case MessageKind.Request:
            case MessageKind.Cancel:
                return message.Index >= 0 && message.Begin >= 0 && message.Length >= 0
                    ? LengthPrefixSize + 1 + RequestPayloadSize
                    : -1;

            case MessageKind.Piece:
                return message.Index >= 0 && message.Begin >= 0 && payload <= maxPayload
                    ? LengthPrefixSize + 1 + PieceHeaderSize + payload
                    : -1;

            case MessageKind.Port:
                return (uint)message.Index <= ushort.MaxValue ? LengthPrefixSize + 1 + 2 : -1;

            default:
                return -1;
        }
    }

    /// <summary>
    /// Encodes <paramref name="message"/> into <paramref name="destination"/>. False if the message cannot be
    /// encoded or the destination is too small; use <see cref="GetEncodedLength"/> to size the buffer.
    /// For Piece, the block is <see cref="WireMessage.Payload"/>; <see cref="WireMessage.Length"/> is not used.
    /// </summary>
    public static bool TryEncode(in WireMessage message, Span<byte> destination, out int written)
    {
        written = 0;

        int total = GetEncodedLength(message);
        if (total < 0 || destination.Length < total)
            return false;

        BinaryPrimitives.WriteUInt32BigEndian(destination, (uint)(total - LengthPrefixSize));

        if (message.Kind == MessageKind.KeepAlive)
        {
            written = total;
            return true;
        }

        destination[LengthPrefixSize] = (byte)message.Kind;
        Span<byte> body = destination[(LengthPrefixSize + 1)..];

        switch (message.Kind)
        {
            case MessageKind.Have:
                BinaryPrimitives.WriteInt32BigEndian(body, message.Index);
                break;

            case MessageKind.Bitfield:
                message.Payload.Span.CopyTo(body);
                break;

            case MessageKind.Request:
            case MessageKind.Cancel:
                BinaryPrimitives.WriteInt32BigEndian(body, message.Index);
                BinaryPrimitives.WriteInt32BigEndian(body[4..], message.Begin);
                BinaryPrimitives.WriteInt32BigEndian(body[8..], message.Length);
                break;

            case MessageKind.Piece:
                BinaryPrimitives.WriteInt32BigEndian(body, message.Index);
                BinaryPrimitives.WriteInt32BigEndian(body[4..], message.Begin);
                message.Payload.Span.CopyTo(body[PieceHeaderSize..]);
                break;

            case MessageKind.Port:
                BinaryPrimitives.WriteUInt16BigEndian(body, (ushort)message.Index);
                break;
        }

        written = total;
        return true;
    }

    /// <summary>
    /// Writes <paramref name="message"/> to a PipeWriter or any other <see cref="IBufferWriter{T}"/>.
    /// False (and nothing written) if the message cannot be encoded.
    /// </summary>
    public static bool TryWrite(IBufferWriter<byte> writer, in WireMessage message)
    {
        int total = GetEncodedLength(message);
        if (total < 0)
            return false;

        if (!TryEncode(message, writer.GetSpan(total), out int written))
            return false;

        writer.Advance(written);
        return true;
    }
}

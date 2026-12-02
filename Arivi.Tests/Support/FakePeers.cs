using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Arivi.MetaInfo;
using Arivi.Wire;

namespace Arivi.Tests.Support;

/// <summary>Reads and writes the real wire protocol on a raw pipe, for scripting a remote peer in tests.</summary>
internal sealed class WireStream(IDuplexPipe pipe)
{
    public async Task<Handshake?> ReadHandshakeAsync(CancellationToken ct)
    {
        while (true)
        {
            ReadResult result = await pipe.Input.ReadAsync(ct);
            ReadOnlySequence<byte> buffer = result.Buffer;
            DecodeStatus status = WireCodec.TryDecodeHandshake(ref buffer, out Handshake handshake, out _);

            // After a successful decode, do not mark the rest as examined: it may already hold the next message.
            if (status == DecodeStatus.Decoded)
            {
                pipe.Input.AdvanceTo(buffer.Start);
                return handshake;
            }

            pipe.Input.AdvanceTo(buffer.Start, buffer.End);

            if (status == DecodeStatus.Error || result.IsCompleted)
                return null;
        }
    }

    /// <summary>The next message, or null when the other side closed.</summary>
    public async Task<WireMessage?> ReadMessageAsync(CancellationToken ct)
    {
        while (true)
        {
            ReadResult result = await pipe.Input.ReadAsync(ct);
            ReadOnlySequence<byte> buffer = result.Buffer;
            DecodeStatus status = WireCodec.TryDecode(ref buffer, out WireMessage message, out _);

            if (status == DecodeStatus.Decoded)
            {
                pipe.Input.AdvanceTo(buffer.Start);
                return message;
            }

            pipe.Input.AdvanceTo(buffer.Start, buffer.End);

            if (status == DecodeStatus.Error || result.IsCompleted)
                return null;
        }
    }

    public async Task SendHandshakeAsync(Handshake handshake, CancellationToken ct)
    {
        WireCodec.TryEncodeHandshake(handshake, pipe.Output.GetSpan(Handshake.Length), out int written);
        pipe.Output.Advance(written);
        await pipe.Output.FlushAsync(ct);
    }

    public async Task SendAsync(WireMessage message, CancellationToken ct)
    {
        WireCodec.TryWrite(pipe.Output, message);
        await pipe.Output.FlushAsync(ct);
    }

    public void Close()
    {
        pipe.Output.Complete();
        pipe.Input.Complete();
    }
}

/// <summary>Scripted remote peers that follow the protocol just enough to exercise a TorrentSession.</summary>
internal static class FakePeers
{
    public static byte[] PeerId(char tag) => System.Text.Encoding.ASCII.GetBytes("-FK0001-" + new string(tag, 12));

    /// <summary>
    /// A seeder: handshakes, announces every piece, unchokes whoever is interested, and serves requests from <paramref name="content"/>.
    /// With <paramref name="corruptFirstServe"/> the first block of each piece is served damaged once, to test retries;
    /// with <paramref name="neverUnchoke"/> it connects and announces its pieces but never lets anyone download.
    /// </summary>
    public static async Task RunSeederAsync(
        Torrent torrent, byte[] content, IDuplexPipe pipe, bool corruptFirstServe = false, InfoHash? infoHashOverride = null,
        CancellationToken ct = default, bool neverUnchoke = false)
    {
        var wire = new WireStream(pipe);
        var corrupted = new HashSet<int>();

        try
        {
            if (await wire.ReadHandshakeAsync(ct) is null)
                return;

            await wire.SendHandshakeAsync(new Handshake(0, infoHashOverride ?? torrent.InfoHash, PeerId('S')), ct);

            var all = new Bitfield(torrent.PieceCount);
            for (int i = 0; i < torrent.PieceCount; i++)
                all.Set(i);

            await wire.SendAsync(WireMessage.Bitfield(all.ToWire()), ct);

            while (await wire.ReadMessageAsync(ct) is { } message)
            {
                if (message.Kind == MessageKind.Interested && !neverUnchoke)
                {
                    await wire.SendAsync(WireMessage.Unchoke, ct);
                }
                else if (message.Kind == MessageKind.Request)
                {
                    byte[] block = content.AsSpan(message.Index * torrent.PieceLength + message.Begin, message.Length).ToArray();
                    if (corruptFirstServe && message.Begin == 0 && corrupted.Add(message.Index))
                        block[0] ^= 0xFF;

                    await wire.SendAsync(WireMessage.Piece(message.Index, message.Begin, block), ct);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException)
        {
            // test is over
        }
        finally
        {
            wire.Close();
        }
    }

    /// <summary>
    /// A leecher that dials in, waits to be unchoked, requests every block and returns the assembled content.
    /// Returns null if the other side never lets it download.
    /// </summary>
    public static async Task<byte[]> RunLeecherAsync(Torrent torrent, IDuplexPipe pipe, CancellationToken ct)
    {
        var wire = new WireStream(pipe);
        byte[] result = new byte[torrent.TotalLength];

        await wire.SendHandshakeAsync(new Handshake(0, torrent.InfoHash, PeerId('L')), ct);
        if (await wire.ReadHandshakeAsync(ct) is null)
            return null;

        await wire.SendAsync(WireMessage.Interested, ct);

        // Wait for the unchoke (a Bitfield or Have may arrive first).
        while (await wire.ReadMessageAsync(ct) is { } message)
        {
            if (message.Kind == MessageKind.Unchoke)
                break;
        }

        for (int piece = 0; piece < torrent.PieceCount; piece++)
        {
            int size = torrent.GetPieceSize(piece);
            for (int begin = 0; begin < size; begin += 16384)
            {
                int length = Math.Min(16384, size - begin);
                await wire.SendAsync(WireMessage.Request(piece, begin, length), ct);

                while (await wire.ReadMessageAsync(ct) is { } reply)
                {
                    if (reply.Kind != MessageKind.Piece)
                        continue;

                    reply.Payload.Span.CopyTo(result.AsSpan(piece * torrent.PieceLength + begin));
                    break;
                }
            }
        }

        wire.Close();
        return result;
    }
}

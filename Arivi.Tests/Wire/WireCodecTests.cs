using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using Arivi.Tests.Support;
using Arivi.Wire;
using Xunit;

namespace Arivi.Tests.Wire;

public class WireCodecTests
{
    private static readonly byte[] Block = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray();

    private static readonly WireMessage[] Samples =
    [
        WireMessage.KeepAlive, WireMessage.Choke, WireMessage.Unchoke, WireMessage.Interested, WireMessage.NotInterested,
        WireMessage.Have(12345),
        WireMessage.Bitfield(new byte[] { 0xFF, 0x80, 0x01 }),
        WireMessage.Bitfield(Array.Empty<byte>()),
        WireMessage.Request(7, 16384, 16384),
        WireMessage.Cancel(7, 0, 16384),
        WireMessage.Piece(3, 32768, Block),
        WireMessage.Port(6881),
    ];

    // xunit cannot serialize WireMessage, so theories get an index into Samples.
    public static IEnumerable<object[]> SampleIndexes() => Enumerable.Range(0, Samples.Length).Select(i => new object[] { i });

    private static byte[] Encode(in WireMessage message)
    {
        byte[] bytes = new byte[WireCodec.GetEncodedLength(message)];
        Assert.True(WireCodec.TryEncode(message, bytes, out int written));
        Assert.Equal(bytes.Length, written);
        return bytes;
    }

    [Theory]
    [MemberData(nameof(SampleIndexes))]
    public void RoundTripsAtEveryChunkSize(int sampleIndex)
    {
        WireMessage expected = Samples[sampleIndex];
        byte[] wire = Encode(expected);

        foreach (int chunk in new[] { 1, 2, 3, 5, 7, 4096 })
        {
            ReadOnlySequence<byte> buffer = Segments.Split(wire, chunk);

            Assert.Equal(DecodeStatus.Decoded, WireCodec.TryDecode(ref buffer, out WireMessage actual, out string error));
            Assert.Null(error);
            Assert.True(buffer.IsEmpty);
            Assert.Equal(expected.Kind, actual.Kind);
            Assert.Equal(expected.Index, actual.Index);
            Assert.Equal(expected.Begin, actual.Begin);
            Assert.Equal(expected.Length, actual.Length);
            Assert.True(expected.Payload.Span.SequenceEqual(actual.Payload.Span));
        }
    }

    [Theory]
    [MemberData(nameof(SampleIndexes))]
    public void EveryStrictPrefixNeedsMoreDataAndLeavesTheBufferUntouched(int sampleIndex)
    {
        byte[] wire = Encode(Samples[sampleIndex]);

        for (int cut = 0; cut < wire.Length; cut++)
        {
            ReadOnlySequence<byte> buffer = Segments.Split(wire[..cut], 3);
            long before = buffer.Length;

            Assert.Equal(DecodeStatus.NeedMoreData, WireCodec.TryDecode(ref buffer, out _, out _));
            Assert.Equal(before, buffer.Length);
        }
    }

    [Fact]
    public void ConsecutiveMessagesAreConsumedOneAtATime()
    {
        ReadOnlySequence<byte> buffer = Segments.Split(Samples.SelectMany(m => Encode(m)).ToArray(), 5);

        int decoded = 0;
        while (WireCodec.TryDecode(ref buffer, out _, out _) == DecodeStatus.Decoded)
            decoded++;

        Assert.Equal(Samples.Length, decoded);
        Assert.True(buffer.IsEmpty);
    }

    [Fact]
    public void OversizedLengthIsRejectedBeforeTheBodyArrives()
    {
        var buffer = new ReadOnlySequence<byte>(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 1 });

        Assert.Equal(DecodeStatus.Error, WireCodec.TryDecode(ref buffer, out _, out string error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Theory]
    [InlineData(new byte[] { 0, 0, 0, 2, 0, 9 })]            // Choke with a payload
    [InlineData(new byte[] { 0, 0, 0, 5, 4, 0x80, 0, 0, 0 })] // Have index above int.MaxValue
    [InlineData(new byte[] { 0, 0, 0, 5, 6, 0, 0, 0, 1 })]    // Request too short
    [InlineData(new byte[] { 0, 0, 0, 3, 7, 0, 0 })]          // Piece shorter than its header
    [InlineData(new byte[] { 0, 0, 0, 2, 9, 0 })]             // Port with one byte
    public void MalformedMessagesAreRejected(byte[] wire)
    {
        var buffer = new ReadOnlySequence<byte>(wire);

        Assert.Equal(DecodeStatus.Error, WireCodec.TryDecode(ref buffer, out _, out string error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void UnknownMessageIdsAreSurfacedSoExtensionsCanBeIgnored()
    {
        var buffer = new ReadOnlySequence<byte>(new byte[] { 0, 0, 0, 3, 20, 7, 8 });

        Assert.Equal(DecodeStatus.Decoded, WireCodec.TryDecode(ref buffer, out WireMessage message, out _));
        Assert.Equal(MessageKind.Unknown, message.Kind);
        Assert.Equal(20, message.Index);
        Assert.Equal(2, message.Payload.Length);
    }

    [Fact]
    public void UnencodableMessagesAreRefusedNotThrown()
    {
        Assert.False(WireCodec.TryEncode(WireMessage.Have(-1), new byte[64], out _));
        Assert.False(WireCodec.TryEncode(WireMessage.Have(1), new byte[3], out _));   // destination too small
        Assert.False(WireCodec.TryEncode(new WireMessage(MessageKind.Port, 70000), new byte[64], out _));
        Assert.Equal(-1, WireCodec.GetEncodedLength(new WireMessage(MessageKind.Unknown)));
    }

    [Fact]
    public void TryWriteAppendsToAnyBufferWriter()
    {
        var writer = new ArrayBufferWriter<byte>();

        Assert.True(WireCodec.TryWrite(writer, WireMessage.Request(1, 2, 3)));
        Assert.True(WireCodec.TryWrite(writer, WireMessage.Choke));
        Assert.False(WireCodec.TryWrite(writer, WireMessage.Have(-5)));   // nothing is written for a bad message

        Assert.Equal(17 + 5, writer.WrittenCount);
    }

    [Fact]
    public void RandomBytesNeverThrowAndAlwaysMakeProgress()
    {
        var random = new Random(12345);

        for (int iteration = 0; iteration < 20_000; iteration++)
        {
            byte[] data = new byte[random.Next(0, 200)];
            random.NextBytes(data);
            if (iteration % 3 == 0 && data.Length >= 4)
            {
                // Bias towards plausible length prefixes so the body decoders are exercised too.
                data[0] = data[1] = data[2] = 0;
                data[3] = (byte)Math.Min(data.Length - 4, random.Next(0, 20));
            }

            ReadOnlySequence<byte> buffer = Segments.Split(data, random.Next(1, 9));
            for (int guard = 0; guard < 1000; guard++)
            {
                long before = buffer.Length;
                if (WireCodec.TryDecode(ref buffer, out _, out _, maxMessageLength: 1 << 16) != DecodeStatus.Decoded)
                    break;

                Assert.True(buffer.Length < before, "a decoded message must consume bytes");
            }

            ReadOnlySequence<byte> handshakeBuffer = Segments.Split(data, random.Next(1, 9));
            WireCodec.TryDecodeHandshake(ref handshakeBuffer, out _, out _);
        }
    }
}

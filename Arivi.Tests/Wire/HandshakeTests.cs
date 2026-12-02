using System;
using System.Buffers;
using System.Linq;
using System.Text;
using Arivi.MetaInfo;
using Arivi.Tests.Support;
using Arivi.Wire;
using Xunit;

namespace Arivi.Tests.Wire;

public class HandshakeTests
{
    private static Handshake Sample()
    {
        Assert.True(InfoHash.TryCreate(Enumerable.Range(1, 20).Select(i => (byte)i).ToArray(), out InfoHash infoHash));
        return new Handshake(
            Handshake.ExtensionProtocolBit | Handshake.DhtBit,
            infoHash,
            Enumerable.Repeat((byte)0xAB, 20).ToArray());
    }

    private static byte[] Encode(Handshake handshake)
    {
        byte[] bytes = new byte[Handshake.Length];
        Assert.True(WireCodec.TryEncodeHandshake(handshake, bytes, out int written));
        Assert.Equal(Handshake.Length, written);
        return bytes;
    }

    [Fact]
    public void ReservedBitsLandInTheDocumentedBytes()
    {
        byte[] wire = Encode(Sample());

        Assert.Equal(19, wire[0]);
        Assert.Equal("BitTorrent protocol", Encoding.ASCII.GetString(wire, 1, 19));
        Assert.Equal(0x10, wire[20 + 5]);   // BEP 10 extension protocol: reserved byte 5
        Assert.Equal(0x01, wire[20 + 7]);   // BEP 5 DHT: reserved byte 7
    }

    [Theory]
    [InlineData(1)]
    [InlineData(13)]
    [InlineData(68)]
    public void RoundTripsAtAnyChunkSize(int chunk)
    {
        Handshake expected = Sample();
        ReadOnlySequence<byte> buffer = Segments.Split(Encode(expected), chunk);

        Assert.Equal(DecodeStatus.Decoded, WireCodec.TryDecodeHandshake(ref buffer, out Handshake actual, out _));
        Assert.True(buffer.IsEmpty);
        Assert.True(actual.InfoHash == expected.InfoHash);
        Assert.True(actual.PeerId.Span.SequenceEqual(expected.PeerId.Span));
        Assert.True(actual.SupportsExtensionProtocol);
        Assert.True(actual.SupportsDht);
        Assert.False(actual.SupportsFastExtension);
    }

    [Fact]
    public void EveryStrictPrefixNeedsMoreData()
    {
        byte[] wire = Encode(Sample());

        for (int cut = 1; cut < wire.Length; cut++)
        {
            ReadOnlySequence<byte> buffer = Segments.Split(wire[..cut], 5);
            Assert.Equal(DecodeStatus.NeedMoreData, WireCodec.TryDecodeHandshake(ref buffer, out _, out _));
        }
    }

    [Fact]
    public void GarbageIsRejectedAsSoonAsItArrives()
    {
        var firstByteWrong = new ReadOnlySequence<byte>(new byte[] { 0x47 });
        var nameWrong = new ReadOnlySequence<byte>(Encoding.ASCII.GetBytes("\u0013BitTorrent protocoX"));

        Assert.Equal(DecodeStatus.Error, WireCodec.TryDecodeHandshake(ref firstByteWrong, out _, out _));
        Assert.Equal(DecodeStatus.Error, WireCodec.TryDecodeHandshake(ref nameWrong, out _, out _));
    }

    [Fact]
    public void EncodingRejectsBadLengthsWithoutThrowing()
    {
        Handshake good = Sample();

        Assert.False(WireCodec.TryEncodeHandshake(good with { PeerId = new byte[19] }, new byte[68], out _));
        Assert.False(WireCodec.TryEncodeHandshake(good with { InfoHash = default }, new byte[68], out _));
        Assert.False(WireCodec.TryEncodeHandshake(good, new byte[67], out _));
    }
}

using Arivi.Wire;
using Xunit;

namespace Arivi.Tests.Wire;

public class BitfieldTests
{
    [Fact]
    public void FirstPieceIsTheHighBitOfTheFirstByte()
    {
        var bitfield = new Bitfield(10);
        bitfield.Set(0);
        bitfield.Set(9);

        Assert.Equal(new byte[] { 0b1000_0000, 0b0100_0000 }, bitfield.ToWire());
        Assert.Equal(2, bitfield.Count);
    }

    [Fact]
    public void SetReportsWhetherAnythingChangedAndIgnoresBadIndexes()
    {
        var bitfield = new Bitfield(8);

        Assert.True(bitfield.Set(3));
        Assert.False(bitfield.Set(3));      // already there
        Assert.False(bitfield.Set(8));      // out of range
        Assert.False(bitfield.Set(-1));
        Assert.False(bitfield.Get(100));
        Assert.Equal(1, bitfield.Count);
    }

    [Fact]
    public void RoundTripsThroughTheWireFormat()
    {
        var original = new Bitfield(13);
        foreach (int piece in new[] { 0, 5, 12 })
            original.Set(piece);

        Assert.True(Bitfield.TryFromWire(original.ToWire(), 13, out Bitfield copy));
        Assert.Equal(3, copy.Count);
        Assert.True(copy.Get(0) && copy.Get(5) && copy.Get(12) && !copy.Get(1));
    }

    [Fact]
    public void RejectsWrongSizeAndSetSpareBits()
    {
        Assert.False(Bitfield.TryFromWire(new byte[] { 0xFF }, 16, out _));            // too short
        Assert.False(Bitfield.TryFromWire(new byte[] { 0xFF, 0xFF, 0x00 }, 16, out _)); // too long
        Assert.False(Bitfield.TryFromWire(new byte[] { 0xFF, 0x01 }, 15, out _));       // spare bit set
        Assert.True(Bitfield.TryFromWire(new byte[] { 0xFF, 0xFE }, 15, out Bitfield ok));
        Assert.Equal(15, ok.Count);
        Assert.True(ok.IsComplete);
    }

    [Fact]
    public void ContainsAnyNotInComparesDirectionally()
    {
        var mine = new Bitfield(16);
        var theirs = new Bitfield(16);
        mine.Set(1);
        theirs.Set(1);
        theirs.Set(9);

        Assert.True(theirs.ContainsAnyNotIn(mine));
        Assert.False(mine.ContainsAnyNotIn(theirs));
    }

    [Fact]
    public void CloneIsIndependent()
    {
        var original = new Bitfield(8);
        original.Set(2);

        Bitfield copy = original.Clone();
        copy.Set(5);

        Assert.False(original.Get(5));
        Assert.Equal(1, original.Count);
        Assert.Equal(2, copy.Count);
    }
}

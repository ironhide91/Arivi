using System;
using System.Numerics;

namespace Arivi.Wire;

/// <summary>
/// A fixed-length set of piece indices, stored exactly as the Bitfield message carries it:
/// the high bit of the first byte is piece 0, and unused trailing bits are zero.
/// Out-of-range indices are ignored rather than thrown on.
/// </summary>
public sealed class Bitfield
{
    private readonly byte[] _bits;

    public Bitfield(int length)
    {
        Length = Math.Max(length, 0);
        _bits = new byte[(Length + 7) >> 3];
    }

    public int Length { get; }

    /// <summary>Number of pieces in the set.</summary>
    public int Count { get; private set; }

    public bool IsComplete => Count == Length;

    public bool Get(int index) =>
        (uint)index < (uint)Length && (_bits[index >> 3] & (0x80 >> (index & 7))) != 0;

    /// <summary>Adds a piece. False if it was already present or the index is out of range.</summary>
    public bool Set(int index)
    {
        if ((uint)index >= (uint)Length)
            return false;

        byte mask = (byte)(0x80 >> (index & 7));
        if ((_bits[index >> 3] & mask) != 0)
            return false;

        _bits[index >> 3] |= mask;
        Count++;
        return true;
    }

    /// <summary>True if this set holds a piece that <paramref name="other"/> lacks.</summary>
    public bool ContainsAnyNotIn(Bitfield other)
    {
        int bytes = Math.Min(_bits.Length, other._bits.Length);
        for (int i = 0; i < bytes; i++)
        {
            if ((_bits[i] & ~other._bits[i]) != 0)
                return true;
        }

        return false;
    }

    public Bitfield Clone()
    {
        var copy = new Bitfield(Length) { Count = Count };
        _bits.CopyTo(copy._bits, 0);
        return copy;
    }

    /// <summary>The wire representation (a copy).</summary>
    public byte[] ToWire() => (byte[])_bits.Clone();

    /// <summary>
    /// Parses a Bitfield message payload for a torrent of <paramref name="length"/> pieces.
    /// Rejects a wrong byte count or any spare trailing bit that is set.
    /// </summary>
    public static bool TryFromWire(ReadOnlySpan<byte> wire, int length, out Bitfield bitfield)
    {
        bitfield = null;

        if (length < 0 || wire.Length != (length + 7) >> 3)
            return false;

        int spareBits = wire.Length * 8 - length;
        if (spareBits > 0 && (wire[^1] & ((1 << spareBits) - 1)) != 0)
            return false;

        var result = new Bitfield(length);
        wire.CopyTo(result._bits);
        foreach (byte b in wire)
            result.Count += BitOperations.PopCount(b);

        bitfield = result;
        return true;
    }
}

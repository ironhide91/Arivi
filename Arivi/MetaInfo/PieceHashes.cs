using System;

namespace FlyingRaijin.Engine.MetaInfo;

/// <summary>
/// The per-piece SHA-1 hashes from the "pieces" field. Wraps the original concatenated buffer
/// instead of slicing it into thousands of separate objects.
/// </summary>
public readonly struct PieceHashes
{
    public const int HashLength = 20;

    private readonly ReadOnlyMemory<byte> _bytes;

    // The reader guarantees the length is a multiple of HashLength.
    internal PieceHashes(ReadOnlyMemory<byte> bytes) => _bytes = bytes;

    public int Count => _bytes.Length / HashLength;

    /// <summary>True if <paramref name="sha1"/> is the expected hash of piece <paramref name="index"/>. False for an out-of-range index.</summary>
    public bool Matches(int index, ReadOnlySpan<byte> sha1) =>
        TryGet(index, out ReadOnlySpan<byte> expected) && expected.SequenceEqual(sha1);

    public bool TryGet(int index, out ReadOnlySpan<byte> hash)
    {
        if ((uint)index >= (uint)Count)
        {
            hash = default;
            return false;
        }

        hash = _bytes.Span.Slice(index * HashLength, HashLength);
        return true;
    }
}

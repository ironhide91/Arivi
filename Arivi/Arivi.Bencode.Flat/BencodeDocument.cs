using System;
using System.Security.Cryptography;

namespace Arivi.Bencode.Flat;

/// <summary>
/// A parsed bencode document. The document retains the supplied memory without copying it.
/// The caller must keep the backing memory alive and must not modify it while this document is in use.
/// </summary>
public sealed class BencodeDocument
{
    internal const int TokenSize = 4;
    internal const int OffsetSlot = 0;
    internal const int LengthSlot = 1;
    internal const int NextSlot = 2;
    internal const int TypeSlot = 3;

    internal const int IntegerType = 0;
    internal const int StringType = 1;
    internal const int ListType = 2;
    internal const int DictionaryType = 3;
    internal const int EndType = 4;

    private readonly ReadOnlyMemory<byte> _data;
    private readonly int[] _tokens;

    internal BencodeDocument(
        ReadOnlyMemory<byte> data,
        int[] tokens,
        int rootIndex,
        int infoOffset,
        int infoLength)
    {
        _data = data;
        _tokens = tokens;
        Root = new BencodeNode(this, rootIndex);
        InfoOffset = infoOffset;
        InfoLength = infoLength;
    }

    public const int InfoHashLength = SHA1.HashSizeInBytes;

    public BencodeNode Root { get; }

    public int InfoOffset { get; }

    public int InfoLength { get; }

    public bool HasInfoDictionary => InfoOffset >= 0;

    /// <summary>Returns the exact encoded bytes of the root dictionary's info value.</summary>
    public ReadOnlyMemory<byte> GetEncodedInfoDictionary()
    {
        if (!HasInfoDictionary)
        {
            throw new InvalidOperationException("The document does not contain an info dictionary.");
        }

        return _data.Slice(InfoOffset, InfoLength);
    }

    public byte[] ComputeInfoHash()
    {
        return SHA1.HashData(GetEncodedInfoDictionary().Span);
    }

    public int ComputeInfoHash(Span<byte> destination)
    {
        return SHA1.HashData(GetEncodedInfoDictionary().Span, destination);
    }

    internal int GetToken(int index, int slot)
    {
        return _tokens[(index * TokenSize) + slot];
    }

    internal ReadOnlyMemory<byte> GetMemory(int offset, int length)
    {
        return _data.Slice(offset, length);
    }

    internal ReadOnlySpan<byte> GetSpan(int offset, int length)
    {
        return _data.Span.Slice(offset, length);
    }

    internal ReadOnlySpan<byte> GetSpan(int offset)
    {
        return _data.Span[offset..];
    }
}

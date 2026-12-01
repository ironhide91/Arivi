using System;
using System.Security.Cryptography;

namespace Arivi.Bencode;

public sealed class BencodeDocument
{
    private readonly byte[] _buffer;

    public const int InfoHashLength = SHA1.HashSizeInBytes;    

    internal BencodeDocument(byte[] buffer, BValue root, int infoOffset, int infoLength)
    {
        _buffer = buffer;
        Root = root;
        InfoOffset = infoOffset;
        InfoLength = infoLength;
    }

    public BValue Root { get; }
    public int InfoOffset { get; }
    public int InfoLength { get; }
    public bool HasInfoDictionary => InfoOffset >= 0;

    /// <summary>The exact original bytes of the root "info" dictionary (what the info-hash is computed over).</summary>
    public ReadOnlyMemory<byte> GetEncodedInfoDictionary() =>
        HasInfoDictionary
            ? new ReadOnlyMemory<byte>(_buffer, InfoOffset, InfoLength)
            : throw new InvalidOperationException("The document does not contain an info dictionary.");

    public byte[] ComputeInfoHash() => SHA1.HashData(GetEncodedInfoDictionary().Span);

    public int ComputeInfoHash(Span<byte> destination) => SHA1.HashData(GetEncodedInfoDictionary().Span, destination);
}

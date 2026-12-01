using System;
using System.Buffers.Binary;

namespace Arivi.MetaInfo;

/// <summary>
/// The 20-byte SHA-1 identity of a torrent: the hash of the exact bencoded bytes of the
/// root "info" dictionary. A value type, so it can be a dictionary key or compared with ==.
/// </summary>
public readonly struct InfoHash : IEquatable<InfoHash>
{
    public const int Length = 20;

    private readonly byte[] _bytes;

    internal InfoHash(byte[] sha1) => _bytes = sha1;

    /// <summary>Copies a 20-byte SHA-1 into an <see cref="InfoHash"/>. False if the length is wrong.</summary>
    public static bool TryCreate(ReadOnlySpan<byte> sha1, out InfoHash infoHash)
    {
        if (sha1.Length != Length)
        {
            infoHash = default;
            return false;
        }

        infoHash = new InfoHash(sha1.ToArray());
        return true;
    }

    /// <summary>The raw hash. Empty for a default(InfoHash).</summary>
    public ReadOnlyMemory<byte> Bytes => _bytes;

    /// <summary>Lowercase hex, the form used in magnet links and tracker logs.</summary>
    public string ToHexString() => _bytes is null ? string.Empty : Convert.ToHexString(_bytes).ToLowerInvariant();

    public bool Equals(InfoHash other) => Bytes.Span.SequenceEqual(other.Bytes.Span);

    public override bool Equals(object obj) => obj is InfoHash other && Equals(other);

    // SHA-1 output is uniformly distributed, so its first four bytes are already a good hash code.
    public override int GetHashCode() =>
        _bytes is { Length: >= 4 } ? BinaryPrimitives.ReadInt32LittleEndian(_bytes) : 0;

    public override string ToString() => ToHexString();

    public static bool operator ==(InfoHash left, InfoHash right) => left.Equals(right);
    public static bool operator !=(InfoHash left, InfoHash right) => !left.Equals(right);
}

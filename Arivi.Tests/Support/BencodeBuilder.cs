using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Arivi.Tests.Support;

/// <summary>Tiny bencode writer so tests can build torrents without depending on the code under test.</summary>
internal static class BencodeBuilder
{
    public static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);
    public static byte[] Str(byte[] bytes) => [.. Ascii($"{bytes.Length}:"), .. bytes];
    public static byte[] Str(string s) => Str(Ascii(s));
    public static byte[] Int(long value) => Ascii($"i{value}e");
    public static byte[] List(params byte[][] items) => [.. Ascii("l"), .. items.SelectMany(i => i), .. Ascii("e")];

    /// <summary>Keys are sorted by ordinal byte order, as bencode requires.</summary>
    public static byte[] Dict(params (string Key, byte[] Value)[] items) =>
    [
        .. Ascii("d"),
        .. items.OrderBy(i => i.Key, StringComparer.Ordinal).SelectMany(i => Str(i.Key).Concat(i.Value)),
        .. Ascii("e"),
    ];

    /// <summary>Piece hashes: SHA-1 of "p0", "p1", ... so a test can recompute any of them.</summary>
    public static byte[] Pieces(int count) =>
        Enumerable.Range(0, count).SelectMany(i => SHA1.HashData(Ascii("p" + i))).ToArray();
}

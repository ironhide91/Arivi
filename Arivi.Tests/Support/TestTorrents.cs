using System;
using System.Linq;
using System.Security.Cryptography;
using Arivi.Bencode;
using Arivi.MetaInfo;
using Xunit;
using static Arivi.Tests.Support.BencodeBuilder;

namespace Arivi.Tests.Support;

/// <summary>Builds real torrents (valid hashes, parsed by the production reader) from in-memory content.</summary>
internal static class TestTorrents
{
    /// <summary>Deterministic pseudo-random bytes, so a mix-up of pieces is detectable.</summary>
    public static byte[] Content(int length, int seed = 1)
    {
        byte[] bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    public static byte[] HashPieces(byte[] content, int pieceLength) =>
        Enumerable.Range(0, (content.Length + pieceLength - 1) / pieceLength)
            .SelectMany(i => SHA1.HashData(content.AsSpan(i * pieceLength, Math.Min(pieceLength, content.Length - i * pieceLength))))
            .ToArray();

    public static Torrent Single(byte[] content, int pieceLength, string name = "data.bin", params string[][] trackerTiers)
    {
        byte[] info = Dict(
            ("length", Int(content.Length)),
            ("name", Str(name)),
            ("piece length", Int(pieceLength)),
            ("pieces", Str(HashPieces(content, pieceLength))));

        return Parse(info, trackerTiers);
    }

    /// <summary>A multi-file torrent whose content is the files concatenated in order.</summary>
    public static Torrent Multi(byte[][] files, string[][] paths, int pieceLength, string name = "bundle")
    {
        byte[] all = files.SelectMany(f => f).ToArray();
        byte[][] entries = files
            .Select((file, i) => Dict(("length", Int(file.Length)), ("path", List(paths[i].Select(Str).ToArray()))))
            .ToArray();

        byte[] info = Dict(
            ("files", List(entries)),
            ("name", Str(name)),
            ("piece length", Int(pieceLength)),
            ("pieces", Str(HashPieces(all, pieceLength))));

        return Parse(info, []);
    }

    private static Torrent Parse(byte[] info, string[][] trackerTiers)
    {
        var items = new System.Collections.Generic.List<(string, byte[])> { ("info", info) };

        if (trackerTiers.Length > 0)
        {
            items.Add(("announce", Str(trackerTiers[0][0])));
            items.Add(("announce-list", List(trackerTiers.Select(t => List(t.Select(Str).ToArray())).ToArray())));
        }

        ParseResult parsed = BencodeReader.Parse(Dict(items.ToArray()));
        Assert.True(parsed.Success, parsed.Message);
        Assert.True(TorrentReader.TryRead(parsed.Document, out Torrent torrent, out string error), error);
        return torrent;
    }
}

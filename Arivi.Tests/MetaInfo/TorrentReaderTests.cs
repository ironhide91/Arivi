using System;
using System.Security.Cryptography;
using Arivi.Bencode;
using Arivi.MetaInfo;
using Xunit;
using static Arivi.Tests.Support.BencodeBuilder;

namespace Arivi.Tests.MetaInfo;

public class TorrentReaderTests
{
    private static bool TryRead(byte[] torrentBytes, out Torrent torrent, out string error)
    {
        ParseResult parsed = BencodeReader.Parse(torrentBytes);
        if (!parsed.Success)
        {
            torrent = null;
            error = "parse: " + parsed.Message;
            return false;
        }

        return TorrentReader.TryRead(parsed.Document, out torrent, out error);
    }

    private static Torrent ReadOrFail(byte[] torrentBytes)
    {
        Assert.True(TryRead(torrentBytes, out Torrent torrent, out string error), error);
        return torrent;
    }

    // Wraps an info dictionary into a minimal torrent.
    private static byte[] WithInfo(byte[] info) => Dict(("info", info));

    private static byte[] SingleFileInfo(long length = 100, string name = "a.bin", long pieceLength = 32, int pieceCount = 4) =>
        Dict(("length", Int(length)), ("name", Str(name)), ("piece length", Int(pieceLength)), ("pieces", Str(Pieces(pieceCount))));

    private static byte[] MultiFileInfo(byte[] files, string name = "root", int pieceCount = 1) =>
        Dict(("files", files), ("name", Str(name)), ("piece length", Int(32)), ("pieces", Str(Pieces(pieceCount))));

    private static byte[] FileEntry(long length, params string[] path) =>
        Dict(("length", Int(length)), ("path", List(Array.ConvertAll(path, Str))));

    [Fact]
    public void ReadsASingleFileTorrent()
    {
        byte[] info = SingleFileInfo();
        byte[] bytes = Dict(
            ("announce", Str("http://t/a")),
            ("comment", Str("hi")),
            ("creation date", Int(1_700_000_000)),
            ("announce-list", List(List(Str("http://t/a"), Str("http://t/b")), List(Int(5)), List(Str("udp://x")))),
            ("info", info));

        Torrent torrent = ReadOrFail(bytes);

        Assert.True(torrent.IsSingleFile);
        Assert.Equal(100, torrent.TotalLength);
        Assert.Equal(32, torrent.PieceLength);
        Assert.Equal(4, torrent.PieceCount);
        Assert.Equal("a.bin", torrent.Name);
        Assert.Equal("http://t/a", torrent.AnnounceUrl);
        Assert.Equal("hi", torrent.Comment);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), torrent.CreationDate);

        TorrentFile file = Assert.Single(torrent.Files);
        Assert.Equal("a.bin", file.Path);
        Assert.Equal(0, file.FirstPiece);
        Assert.Equal(3, file.LastPiece);

        // A malformed tier is skipped, the good ones survive.
        Assert.Equal(2, torrent.TrackerTiers.Count);
        Assert.Equal(2, torrent.TrackerTiers[0].Count);
        Assert.Equal("udp://x", torrent.TrackerTiers[1][0]);
    }

    [Fact]
    public void InfoHashIsTheSha1OfTheOriginalInfoBytes()
    {
        byte[] info = SingleFileInfo();

        Torrent torrent = ReadOrFail(WithInfo(info));

        Assert.True(torrent.InfoHash.Bytes.Span.SequenceEqual(SHA1.HashData(info)));
        Assert.Equal(40, torrent.InfoHash.ToHexString().Length);
    }

    [Fact]
    public void LastPieceIsShorterAndOutOfRangeIndexesHaveNoSize()
    {
        Torrent torrent = ReadOrFail(WithInfo(SingleFileInfo()));

        Assert.Equal(32, torrent.GetPieceSize(0));
        Assert.Equal(4, torrent.GetPieceSize(3));
        Assert.Equal(0, torrent.GetPieceSize(4));
        Assert.Equal(0, torrent.GetPieceSize(-1));
    }

    [Fact]
    public void PieceHashesMatchByIndex()
    {
        Torrent torrent = ReadOrFail(WithInfo(SingleFileInfo()));

        Assert.True(torrent.Pieces.Matches(2, SHA1.HashData(Ascii("p2"))));
        Assert.False(torrent.Pieces.Matches(2, SHA1.HashData(Ascii("p3"))));
        Assert.False(torrent.Pieces.Matches(99, new byte[20]));   // out of range is false, not a throw
    }

    [Fact]
    public void MultiFileTorrentGetsOffsetsAndPieceRanges()
    {
        // 30 + 0 + 40 = 70 bytes at piece length 32 = 3 pieces, with an empty file in the middle.
        byte[] files = List(FileEntry(30, "d", "one"), FileEntry(0, "empty"), FileEntry(40, "d", "two"));
        byte[] info = Dict(("files", files), ("name", Str("root")), ("piece length", Int(32)),
            ("pieces", Str(Pieces(3))), ("private", Int(1)));

        Torrent torrent = ReadOrFail(WithInfo(info));

        Assert.False(torrent.IsSingleFile);
        Assert.True(torrent.IsPrivate);
        Assert.Equal(70, torrent.TotalLength);
        Assert.Equal(3, torrent.Files.Count);

        Assert.Equal("d/one", torrent.Files[0].Path);
        Assert.Equal(0, torrent.Files[0].FirstPiece);
        Assert.Equal(0, torrent.Files[0].LastPiece);

        // An empty file has an empty piece range: LastPiece is one below FirstPiece.
        Assert.Equal(30, torrent.Files[1].Offset);
        Assert.Equal(torrent.Files[1].FirstPiece - 1, torrent.Files[1].LastPiece);

        Assert.Equal(30, torrent.Files[2].Offset);
        Assert.Equal(0, torrent.Files[2].FirstPiece);
        Assert.Equal(2, torrent.Files[2].LastPiece);
    }

    [Fact]
    public void AbsentOptionalFieldsAreEmptyNotNull()
    {
        Torrent torrent = ReadOrFail(WithInfo(SingleFileInfo()));

        Assert.Equal(string.Empty, torrent.AnnounceUrl);
        Assert.Null(torrent.CreationDate);
        Assert.Empty(torrent.TrackerTiers);
        Assert.False(torrent.IsPrivate);
    }

    public static TheoryData<string, byte[]> InvalidTorrents() => new()
    {
        { "wrong piece count", WithInfo(SingleFileInfo(pieceCount: 3)) },
        { "pieces not a multiple of 20", WithInfo(Dict(("length", Int(10)), ("name", Str("a")), ("piece length", Int(32)), ("pieces", Str(new byte[19])))) },
        { "zero piece length", WithInfo(SingleFileInfo(pieceLength: 0, pieceCount: 1)) },
        { "negative length", WithInfo(SingleFileInfo(length: -1, pieceCount: 1)) },
        { "zero total length", WithInfo(SingleFileInfo(length: 0, pieceCount: 1)) },
        { "missing info", Dict(("announce", Str("x"))) },
        { "info is not a dictionary", Dict(("info", Int(3))) },
        { "root is not a dictionary", List(Int(1)) },
        { "empty files list", WithInfo(MultiFileInfo(List())) },
        { "name is '..'", WithInfo(SingleFileInfo(name: "..", pieceCount: 4)) },
        { "path traversal", WithInfo(MultiFileInfo(List(FileEntry(10, "..", "etc")))) },
        { "path component with a separator", WithInfo(MultiFileInfo(List(FileEntry(10, "a/b")))) },
        { "total length overflows", WithInfo(MultiFileInfo(List(FileEntry(long.MaxValue, "a"), FileEntry(1, "b")))) },
        { "length has the wrong type", WithInfo(Dict(("length", Str("10")), ("name", Str("a")), ("piece length", Int(32)), ("pieces", Str(Pieces(1))))) },
    };

    [Theory]
    [MemberData(nameof(InvalidTorrents))]
    public void InvalidTorrentsFailCleanlyWithAMessage(string reason, byte[] bytes)
    {
        Assert.False(TryRead(bytes, out Torrent torrent, out string error), reason);
        Assert.Null(torrent);
        Assert.False(string.IsNullOrEmpty(error));
    }
}

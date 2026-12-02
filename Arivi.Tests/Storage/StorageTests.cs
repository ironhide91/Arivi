using System;
using System.IO;
using System.Threading.Tasks;
using Arivi.MetaInfo;
using Arivi.Storage;
using Arivi.Tests.Support;
using Arivi.Wire;
using Xunit;

namespace Arivi.Tests.Storage;

public class StorageTests
{
    // Three files: 30 + 0 + 70 = 100 bytes, piece length 32 -> boundaries fall inside files and between them.
    private static readonly byte[] Content = TestTorrents.Content(100);

    private static Torrent MultiFileTorrent() => TestTorrents.Multi(
        [Content[..30], [], Content[30..]],
        [["a", "one.bin"], ["empty.bin"], ["b", "two.bin"]],
        pieceLength: 32);

    [Fact]
    public async Task MemoryStoreRoundTripsAndChecksRanges()
    {
        Torrent torrent = TestTorrents.Single(Content, 32);
        var store = new MemoryPieceStore(torrent);

        Assert.True(store.IsNew);
        Assert.True((await store.WriteAsync(10, new byte[] { 1, 2, 3 })).Success);

        byte[] back = new byte[3];
        Assert.True((await store.ReadAsync(10, back)).Success);
        Assert.Equal(new byte[] { 1, 2, 3 }, back);

        Assert.False((await store.WriteAsync(99, new byte[2])).Success);       // runs past the end
        Assert.False((await store.ReadAsync(-1, new byte[1])).Success);
        Assert.False(new MemoryPieceStore(torrent, Content).IsNew);
    }

    [Fact]
    public async Task DiskStoreSplitsRangesAcrossFilesAndPreallocates()
    {
        using var temp = new TempDirectory();
        Torrent torrent = MultiFileTorrent();

        Assert.True(DiskPieceStore.TryOpen(torrent, temp.Path, out DiskPieceStore store).Success);
        using (store)
        {
            Assert.True(store.IsNew);
            Assert.Equal(30, new FileInfo(Path.Combine(temp.Path, "bundle", "a", "one.bin")).Length);   // preallocated
            Assert.True(File.Exists(Path.Combine(temp.Path, "bundle", "empty.bin")));                   // empty file still created

            // One write that starts inside file 1 and ends inside file 3 (skipping the empty file).
            Assert.True((await store.WriteAsync(20, Content[20..60])).Success);

            byte[] back = new byte[40];
            Assert.True((await store.ReadAsync(20, back)).Success);
            Assert.Equal(Content[20..60], back);
        }

        byte[] second = await File.ReadAllBytesAsync(Path.Combine(temp.Path, "bundle", "b", "two.bin"));
        Assert.Equal(Content[30..60], second[..30]);                    // bytes landed in the right file at the right offset
    }

    [Fact]
    public async Task DiskStoreRefusesOutOfRangeAccessInsteadOfThrowing()
    {
        using var temp = new TempDirectory();
        Assert.True(DiskPieceStore.TryOpen(MultiFileTorrent(), temp.Path, out DiskPieceStore store).Success);

        using (store)
        {
            Assert.False((await store.WriteAsync(95, new byte[10])).Success);
            Assert.False((await store.ReadAsync(-5, new byte[1])).Success);
        }

        Assert.False((await store.ReadAsync(0, new byte[1])).Success);   // after Dispose: a failed result, not an exception
    }

    [Fact]
    public void ReopeningExistingFilesIsNotNew()
    {
        using var temp = new TempDirectory();
        Torrent torrent = TestTorrents.Single(Content, 32, "one.bin");

        Assert.True(DiskPieceStore.TryOpen(torrent, temp.Path, out DiskPieceStore first).Success);
        first.Dispose();
        Assert.True(DiskPieceStore.TryOpen(torrent, temp.Path, out DiskPieceStore second).Success);
        using (second)
            Assert.False(second.IsNew);
    }

    [Fact]
    public void ReportsAnUnusableDirectoryAsAFailedResult()
    {
        using var temp = new TempDirectory();
        string blocker = Path.Combine(temp.Path, "file-not-folder");
        File.WriteAllText(blocker, "x");

        IoResult result = DiskPieceStore.TryOpen(TestTorrents.Single(Content, 32), Path.Combine(blocker, "sub"), out DiskPieceStore store);

        Assert.False(result.Success);
        Assert.Null(store);
        Assert.False(string.IsNullOrEmpty(result.Error));
    }

    [Fact]
    public async Task ScannerFindsExactlyTheIntactPieces()
    {
        Torrent torrent = TestTorrents.Single(Content, 32);   // 4 pieces: 32, 32, 32, 4
        byte[] partial = (byte[])Content.Clone();
        partial[40] ^= 0xFF;                                  // damage piece 1
        Array.Clear(partial, 64, 36);                         // pieces 2 and 3 are blank

        Bitfield have = await PieceScanner.ScanAsync(torrent, new MemoryPieceStore(torrent, partial));

        Assert.True(have.Get(0));
        Assert.False(have.Get(1) || have.Get(2) || have.Get(3));
        Assert.Equal(1, have.Count);

        Assert.True((await PieceScanner.ScanAsync(torrent, new MemoryPieceStore(torrent, Content))).IsComplete);
    }
}

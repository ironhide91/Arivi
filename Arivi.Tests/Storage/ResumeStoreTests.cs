using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Arivi.MetaInfo;
using Arivi.Storage;
using Arivi.Tests.Support;
using Arivi.Wire;
using Xunit;

namespace Arivi.Tests.Storage;

public class ResumeStoreTests
{
    private static readonly byte[] Content = TestTorrents.Content(100);
    private static readonly Torrent Torrent = TestTorrents.Single(Content, 32);      // 4 pieces
    private const string Fingerprint = "fingerprint-A";

    private static Bitfield Pieces(params int[] pieces)
    {
        var bitfield = new Bitfield(Torrent.PieceCount);
        foreach (int piece in pieces)
            bitfield.Set(piece);
        return bitfield;
    }

    [Fact]
    public async Task RoundTripsTheVerifiedPieces()
    {
        using var temp = new TempDirectory();
        var store = new FileResumeStore(Path.Combine(temp.Path, "resume"));      // the directory is created on demand

        Assert.True((await store.SaveAsync(Torrent, Pieces(0, 2), Fingerprint)).Success);
        Bitfield loaded = await store.LoadAsync(Torrent, Fingerprint);

        Assert.NotNull(loaded);
        Assert.True(loaded.Get(0) && loaded.Get(2) && !loaded.Get(1) && !loaded.Get(3));
        Assert.Equal(2, loaded.Count);
    }

    [Fact]
    public async Task NoRecordMeansNull()
    {
        using var temp = new TempDirectory();

        Assert.Null(await new FileResumeStore(temp.Path).LoadAsync(Torrent, Fingerprint));
    }

    [Fact]
    public async Task ARecordIsOnlyTrustedWhileTheContentFingerprintMatches()
    {
        using var temp = new TempDirectory();
        var store = new FileResumeStore(temp.Path);
        await store.SaveAsync(Torrent, Pieces(0, 1, 2, 3), Fingerprint);

        Assert.NotNull(await store.LoadAsync(Torrent, Fingerprint));
        Assert.Null(await store.LoadAsync(Torrent, "fingerprint-B"));    // the files changed since it was saved
        Assert.Null(await store.LoadAsync(Torrent, null));               // cannot tell, so cannot trust
    }

    [Fact]
    public async Task WithoutAFingerprintNothingIsSaved()
    {
        using var temp = new TempDirectory();
        var store = new FileResumeStore(temp.Path);

        IoResult result = await store.SaveAsync(Torrent, Pieces(0), fingerprint: null);

        Assert.False(result.Success);
        Assert.False(File.Exists(store.PathFor(Torrent)));
    }

    [Fact]
    public async Task ARecordForADifferentTorrentIsRejectedEvenUnderTheRightFileName()
    {
        using var temp = new TempDirectory();
        var store = new FileResumeStore(temp.Path);
        Torrent other = TestTorrents.Single(TestTorrents.Content(100, seed: 5), 32);
        await store.SaveAsync(other, Pieces(0, 1), Fingerprint);

        File.Copy(store.PathFor(other), store.PathFor(Torrent));       // as if someone renamed it

        Assert.Null(await store.LoadAsync(Torrent, Fingerprint));
    }

    [Fact]
    public async Task DamagedRecordsAreIgnoredNotTrusted()
    {
        using var temp = new TempDirectory();
        var store = new FileResumeStore(temp.Path);
        await store.SaveAsync(Torrent, Pieces(0, 1, 2, 3), Fingerprint);
        string path = store.PathFor(Torrent);
        byte[] good = await File.ReadAllBytesAsync(path);

        // Flip one bit anywhere in the file: the checksum catches it.
        for (int position = 0; position < good.Length; position += 7)
        {
            byte[] damaged = (byte[])good.Clone();
            damaged[position] ^= 0x01;
            await File.WriteAllBytesAsync(path, damaged);

            Assert.Null(await store.LoadAsync(Torrent, Fingerprint));
        }

        await File.WriteAllBytesAsync(path, good[..(good.Length - 5)]);                       // truncated
        Assert.Null(await store.LoadAsync(Torrent, Fingerprint));

        await File.WriteAllBytesAsync(path, [1, 2, 3]);                                       // far too short
        Assert.Null(await store.LoadAsync(Torrent, Fingerprint));

        await File.WriteAllBytesAsync(path, TestTorrents.Content(500, seed: 9));              // garbage
        Assert.Null(await store.LoadAsync(Torrent, Fingerprint));

        await File.WriteAllBytesAsync(path, good);                                            // and the original still works
        Assert.NotNull(await store.LoadAsync(Torrent, Fingerprint));
    }

    [Fact]
    public async Task SavingReplacesTheOldRecordAndLeavesNoTemporaryFiles()
    {
        using var temp = new TempDirectory();
        var store = new FileResumeStore(temp.Path);

        await store.SaveAsync(Torrent, Pieces(0), Fingerprint);
        await store.SaveAsync(Torrent, Pieces(0, 1, 2), "fingerprint-B");

        Assert.Equal(2, (await store.LoadAsync(Torrent, "fingerprint-B")).Count - 1);
        Assert.Null(await store.LoadAsync(Torrent, Fingerprint));
        Assert.Equal(new[] { store.PathFor(Torrent) }, Directory.GetFiles(temp.Path));
    }

    [Fact]
    public async Task DeleteForgetsTheRecordAndIsHarmlessWhenThereIsNone()
    {
        using var temp = new TempDirectory();
        var store = new FileResumeStore(temp.Path);
        await store.SaveAsync(Torrent, Pieces(0), Fingerprint);

        Assert.True((await store.DeleteAsync(Torrent)).Success);
        Assert.Null(await store.LoadAsync(Torrent, Fingerprint));
        Assert.True((await store.DeleteAsync(Torrent)).Success);
    }

    [Fact]
    public async Task AnUnusableDirectoryIsAFailedResultNotAnException()
    {
        using var temp = new TempDirectory();
        string blocker = Path.Combine(temp.Path, "a-file");
        await File.WriteAllTextAsync(blocker, "x");
        var store = new FileResumeStore(Path.Combine(blocker, "sub"));

        IoResult save = await store.SaveAsync(Torrent, Pieces(0), Fingerprint);

        Assert.False(save.Success);
        Assert.False(string.IsNullOrEmpty(save.Error));
        Assert.Null(await store.LoadAsync(Torrent, Fingerprint));
    }

    // ---------------------------------------------------------------- spot check

    private static Bitfield All() => Pieces(0, 1, 2, 3);

    [Fact]
    public async Task SpotCheckPassesWhenTheSampledPiecesAreIntact()
    {
        var store = new MemoryPieceStore(Torrent, Content);

        Assert.True(await PieceScanner.SpotCheckAsync(Torrent, store, All(), samples: 8));
        Assert.True(await PieceScanner.SpotCheckAsync(Torrent, store, Pieces(), samples: 8));    // nothing claimed, nothing to doubt
    }

    [Fact]
    public async Task SpotCheckAlwaysSamplesTheFirstAndLastClaimedPieces()
    {
        byte[] damagedFirst = (byte[])Content.Clone();
        damagedFirst[0] ^= 0xFF;
        byte[] damagedLast = (byte[])Content.Clone();
        damagedLast[^1] ^= 0xFF;

        Assert.False(await PieceScanner.SpotCheckAsync(Torrent, new MemoryPieceStore(Torrent, damagedFirst), All(), samples: 2));
        Assert.False(await PieceScanner.SpotCheckAsync(Torrent, new MemoryPieceStore(Torrent, damagedLast), All(), samples: 2));
    }

    [Fact]
    public async Task SpotCheckOnlyLooksAtAFewPiecesWhichIsTheTradeOff()
    {
        byte[] damagedMiddle = (byte[])Content.Clone();
        damagedMiddle[40] ^= 0xFF;                                          // piece 1, which a 2-piece sample skips
        var store = new MemoryPieceStore(Torrent, damagedMiddle);

        Assert.True(await PieceScanner.SpotCheckAsync(Torrent, store, All(), samples: 2));
        Assert.False(await PieceScanner.SpotCheckAsync(Torrent, store, All(), samples: 4));
    }

    [Fact]
    public async Task SpotCheckCountsAnUnreadablePieceAsBad()
    {
        var store = new MemoryPieceStore(Torrent, Content[..50]);         // the data ends partway: pieces 2 and 3 cannot be verified

        Assert.False(await PieceScanner.SpotCheckAsync(Torrent, store, All(), samples: 8));
    }
}

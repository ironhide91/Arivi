using System;
using System.IO;
using System.Buffers;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Arivi.MetaInfo;
using Arivi.Peers;
using Arivi.Storage;
using Arivi.Tests.Support;
using Arivi.Torrents;
using Arivi.Trackers;
using Arivi.Wire;
using Xunit;

namespace Arivi.Tests.Torrents;

/// <summary>End-to-end: real sessions, real wire protocol, real pipes; only the far end of the wire is scripted.</summary>
public class TorrentSessionTests
{
    private const int PieceLength = 32 * 1024;

    // 100,000 bytes = 3 full pieces + a short last piece; blocks are 16 KiB.
    private static readonly byte[] Content = TestTorrents.Content(100_000);

    // Each session needs its own seed: the seed also decides the peer id, and a session refuses to connect to its own id.
    private static SessionOptions FastOptions(int seed = 1) => new()
    {
        TickIntervalMs = 20,
        Torrent = new TorrentConfig(ChokeIntervalMs: 100),
        RandomSeed = seed,
    };

    private static Torrent MakeTorrent(params string[][] tiers) => TestTorrents.Single(Content, PieceLength, "data.bin", tiers);

    private static (IDuplexPipe Session, IDuplexPipe Peer) Link() => DuplexPipe.CreatePair();

    [Fact]
    public async Task DownloadsATorrentFromASeeder()
    {
        Torrent torrent = MakeTorrent();
        var store = new MemoryPieceStore(torrent);
        await using var session = new TorrentSession(torrent, store, options: FastOptions());

        (IDuplexPipe ours, IDuplexPipe theirs) = Link();
        session.AddPeer(ours, isInitiator: true);                 // added before Start: admitted once the torrent is running
        _ = FakePeers.RunSeederAsync(torrent, Content, theirs);
        session.Start();

        Assert.Equal(TorrentState.Seeding, await Wait.ForAsync(session.Finished, "the download to finish"));
        Assert.True(store.Content.Span.SequenceEqual(Content));
        Assert.Equal(Content.Length, session.Downloaded);
        Assert.Null(session.Error);
    }

    [Fact]
    public async Task ADamagedPieceIsDetectedAndFetchedAgain()
    {
        Torrent torrent = MakeTorrent();
        var store = new MemoryPieceStore(torrent);
        await using var session = new TorrentSession(torrent, store, options: FastOptions());

        (IDuplexPipe ours, IDuplexPipe theirs) = Link();
        session.AddPeer(ours, isInitiator: true);
        _ = FakePeers.RunSeederAsync(torrent, Content, theirs, corruptFirstServe: true);
        session.Start();

        Assert.Equal(TorrentState.Seeding, await Wait.ForAsync(session.Finished, "the download to finish"));
        Assert.True(store.Content.Span.SequenceEqual(Content));        // nothing damaged ever reached storage
        Assert.True(session.Downloaded > Content.Length);              // the bad pieces were transferred twice
    }

    [Fact]
    public async Task ServesAPeerThatAsksForData()
    {
        Torrent torrent = MakeTorrent();
        var store = new MemoryPieceStore(torrent, Content);            // already complete, found by the startup scan
        await using var session = new TorrentSession(torrent, store, options: FastOptions());
        session.Start();

        Assert.Equal(TorrentState.Seeding, await Wait.ForAsync(session.Finished, "the startup scan"));

        (IDuplexPipe ours, IDuplexPipe theirs) = Link();
        session.AddPeer(ours, isInitiator: false);                      // an inbound connection

        byte[] downloaded = await Wait.ForAsync(FakePeers.RunLeecherAsync(torrent, theirs, default), "the leecher to finish");

        Assert.True(downloaded.AsSpan().SequenceEqual(Content));
        Assert.Equal(Content.Length, session.Uploaded);
    }

    [Fact]
    public async Task TwoSessionsTransferATorrentAndThenDisconnectAsBothAreSeeds()
    {
        Torrent torrent = MakeTorrent();
        var leecherStore = new MemoryPieceStore(torrent);
        await using var seeder = new TorrentSession(torrent, new MemoryPieceStore(torrent, Content), options: FastOptions());
        await using var leecher = new TorrentSession(torrent, leecherStore, options: FastOptions(seed: 2));

        (IDuplexPipe leecherEnd, IDuplexPipe seederEnd) = Link();
        seeder.AddPeer(seederEnd, isInitiator: false);
        leecher.AddPeer(leecherEnd, isInitiator: true);
        seeder.Start();
        leecher.Start();

        Assert.Equal(TorrentState.Seeding, await Wait.ForAsync(leecher.Finished, "the leecher to finish"));
        Assert.True(leecherStore.Content.Span.SequenceEqual(Content));
        Assert.Equal(Content.Length, seeder.Uploaded);

        await Wait.UntilAsync(() => leecher.PeerCount == 0 && seeder.PeerCount == 0, "both seeds to drop the connection");
    }

    [Fact]
    public async Task FindsPeersThroughTheTrackerAndDialsThem()
    {
        Torrent torrent = MakeTorrent(["http://tracker.test/announce"]);
        var store = new MemoryPieceStore(torrent);
        var tracker = new FakeTrackerClient(new IPEndPoint(IPAddress.Parse("10.1.2.3"), 6881));
        var connector = new FakeConnector((endpoint, remote) => { _ = FakePeers.RunSeederAsync(torrent, Content, remote); });
        await using var session = new TorrentSession(torrent, store, tracker, connector, FastOptions());

        session.Start();

        Assert.Equal(TorrentState.Seeding, await Wait.ForAsync(session.Finished, "the download to finish"));
        Assert.True(store.Content.Span.SequenceEqual(Content));
        Assert.Equal(1, connector.Attempts);
        await Wait.UntilAsync(() => tracker.Events.Contains(AnnounceEvent.Completed), "the Completed announce");
        Assert.Equal(AnnounceEvent.Started, tracker.Events[0]);
    }

    [Fact]
    public async Task ResumesWithoutDownloadingWhatItAlreadyHas()
    {
        Torrent torrent = MakeTorrent();
        byte[] partial = new byte[Content.Length];
        Content.AsSpan(0, 2 * PieceLength).CopyTo(partial);              // pieces 0 and 1 are already on disk

        var store = new MemoryPieceStore(torrent, partial);
        await using var session = new TorrentSession(torrent, store, options: FastOptions());
        (IDuplexPipe ours, IDuplexPipe theirs) = Link();
        session.AddPeer(ours, isInitiator: true);
        _ = FakePeers.RunSeederAsync(torrent, Content, theirs);
        session.Start();

        Assert.Equal(TorrentState.Seeding, await Wait.ForAsync(session.Finished, "the download to finish"));
        Assert.True(store.Content.Span.SequenceEqual(Content));
        Assert.Equal(Content.Length - 2 * PieceLength, session.Downloaded);
    }

    [Fact]
    public async Task DownloadsAMultiFileTorrentOntoRealFiles()
    {
        using var temp = new TempDirectory();
        byte[][] files = [Content[..40_000], Content[40_000..40_000], Content[40_000..]];     // second file is empty
        Torrent torrent = TestTorrents.Multi(files, [["a", "one.bin"], ["empty.bin"], ["two.bin"]], PieceLength);

        Assert.True(DiskPieceStore.TryOpen(torrent, temp.Path, out DiskPieceStore store).Success);
        using (store)
        {
            await using var session = new TorrentSession(torrent, store, options: FastOptions());
            (IDuplexPipe ours, IDuplexPipe theirs) = Link();
            session.AddPeer(ours, isInitiator: true);
            _ = FakePeers.RunSeederAsync(torrent, Content, theirs);
            session.Start();

            Assert.Equal(TorrentState.Seeding, await Wait.ForAsync(session.Finished, "the download to finish"));
        }

        Assert.Equal(files[0], await File.ReadAllBytesAsync(Path.Combine(temp.Path, "bundle", "a", "one.bin")));
        Assert.Empty(await File.ReadAllBytesAsync(Path.Combine(temp.Path, "bundle", "empty.bin")));
        Assert.Equal(files[2], await File.ReadAllBytesAsync(Path.Combine(temp.Path, "bundle", "two.bin")));
    }

    [Fact]
    public async Task DropsAPeerOnADifferentTorrentAndKeepsGoing()
    {
        Torrent torrent = MakeTorrent();
        Torrent other = TestTorrents.Single(TestTorrents.Content(5000, seed: 77), 1024);
        var store = new MemoryPieceStore(torrent);
        await using var session = new TorrentSession(torrent, store, options: FastOptions());
        session.Start();

        (IDuplexPipe badOurs, IDuplexPipe badTheirs) = Link();
        _ = FakePeers.RunSeederAsync(torrent, Content, badTheirs, infoHashOverride: other.InfoHash);
        session.AddPeer(badOurs, isInitiator: true);

        await Wait.UntilAsync(() => session.PeerCount == 0 && session.State == TorrentState.Downloading, "the wrong peer to be dropped");

        (IDuplexPipe ours, IDuplexPipe theirs) = Link();
        _ = FakePeers.RunSeederAsync(torrent, Content, theirs);
        session.AddPeer(ours, isInitiator: true);

        Assert.Equal(TorrentState.Seeding, await Wait.ForAsync(session.Finished, "the download to finish"));
        Assert.True(store.Content.Span.SequenceEqual(Content));
    }

    [Fact]
    public async Task DownloadsFromSeveralPeersAtOnce()
    {
        Torrent torrent = MakeTorrent();
        var store = new MemoryPieceStore(torrent);
        await using var session = new TorrentSession(torrent, store, options: FastOptions());

        for (int i = 0; i < 3; i++)
        {
            (IDuplexPipe ours, IDuplexPipe theirs) = Link();
            _ = FakePeers.RunSeederAsync(torrent, Content, theirs);
            session.AddPeer(ours, isInitiator: true);
        }

        session.Start();

        Assert.Equal(TorrentState.Seeding, await Wait.ForAsync(session.Finished, "the download to finish"));
        Assert.True(store.Content.Span.SequenceEqual(Content));
    }

    [Fact]
    public async Task DropsAPeerThatSendsAnAbsurdlyLargeMessage()
    {
        Torrent torrent = MakeTorrent();
        await using var session = new TorrentSession(torrent, new MemoryPieceStore(torrent), options: FastOptions());
        session.Start();

        (IDuplexPipe ours, IDuplexPipe theirs) = Link();
        session.AddPeer(ours, isInitiator: true);
        var wire = new WireStream(theirs);
        Assert.NotNull(await Wait.ForAsync(wire.ReadHandshakeAsync(default), "our handshake"));
        await wire.SendHandshakeAsync(new Handshake(0, torrent.InfoHash, FakePeers.PeerId('X')), default);
        await Wait.UntilAsync(() => session.PeerCount == 1, "the peer to be admitted");

        theirs.Output.Write(new byte[] { 0x00, 0x10, 0x00, 0x00, 0x07 });      // announces a 1 MiB message
        await theirs.Output.FlushAsync();

        await Wait.UntilAsync(() => session.PeerCount == 0, "the peer to be dropped");
        Assert.Equal(TorrentState.Downloading, session.State);                  // the torrent itself is fine
    }

    [Fact]
    public async Task AStorageFailureEndsInTheErrorState()
    {
        Torrent torrent = MakeTorrent();
        var store = new FailingStore(new MemoryPieceStore(torrent), allowedWrites: 1);
        await using var session = new TorrentSession(torrent, store, options: FastOptions());
        (IDuplexPipe ours, IDuplexPipe theirs) = Link();
        session.AddPeer(ours, isInitiator: true);
        _ = FakePeers.RunSeederAsync(torrent, Content, theirs);
        session.Start();

        Assert.Equal(TorrentState.Error, await Wait.ForAsync(session.Finished, "the failure"));
        Assert.Contains("disk is full", session.Error);
        await Wait.UntilAsync(() => session.PeerCount == 0, "peers to be disconnected");
    }

    [Fact]
    public async Task StoppingDisconnectsPeersAndSaysGoodbyeToTheTracker()
    {
        Torrent torrent = MakeTorrent(["http://tracker.test/announce"]);
        var tracker = new FakeTrackerClient();
        await using var session = new TorrentSession(torrent, new MemoryPieceStore(torrent), tracker, options: FastOptions());
        (IDuplexPipe ours, IDuplexPipe theirs) = Link();
        session.AddPeer(ours, isInitiator: true);
        _ = FakePeers.RunSeederAsync(torrent, Content, theirs, neverUnchoke: true);   // connects, but nothing downloads
        session.Start();
        await Wait.UntilAsync(() => session.PeerCount == 1, "the peer to connect");

        await session.StopAsync();

        Assert.Equal(TorrentState.Stopped, session.State);
        await Wait.UntilAsync(() => session.PeerCount == 0, "peers to be dropped");
        await Wait.UntilAsync(() => tracker.Events.Contains(AnnounceEvent.Stopped), "the Stopped announce");
        Assert.Equal(TorrentState.Stopped, await Wait.ForAsync(session.Finished, "finished to be signalled"));
    }

    // ---------------------------------------------------------------- restarting on real files with resume data

    private static readonly byte[] BigContent = TestTorrents.Content(40 * 16384);       // 40 pieces of 16 KiB
    private static readonly Torrent BigTorrent = TestTorrents.Single(BigContent, 16384, "big.bin");

    // One run of the torrent against files and a resume directory on disk: start, wait until it is seeding, stop cleanly.
    private static async Task<(long Downloaded, int Reads)> RunOnDiskAsync(string downloads, string resumeDirectory, bool withSeeder)
    {
        Assert.True(DiskPieceStore.TryOpen(BigTorrent, downloads, out DiskPieceStore disk).Success);
        using (disk)
        {
            var counted = new CountingStore(disk);
            await using var session = new TorrentSession(
                BigTorrent, counted, options: FastOptions(), resumeStore: new FileResumeStore(resumeDirectory));

            if (withSeeder)
            {
                (IDuplexPipe ours, IDuplexPipe theirs) = Link();
                session.AddPeer(ours, isInitiator: true);
                _ = FakePeers.RunSeederAsync(BigTorrent, BigContent, theirs);
            }

            session.Start();
            Assert.Equal(TorrentState.Seeding, await Wait.ForAsync(session.Finished, "the torrent to be complete"));
            await session.StopAsync();                       // waits for the final resume record

            return (session.Downloaded, counted.Reads);
        }
    }

    [Fact]
    public async Task ARestartTrustsItsResumeRecordInsteadOfHashingEverything()
    {
        using var temp = new TempDirectory();
        string resume = Path.Combine(temp.Path, "resume");

        (long firstDownload, _) = await RunOnDiskAsync(temp.Path, resume, withSeeder: true);
        Assert.Equal(BigContent.Length, firstDownload);
        Assert.True(File.Exists(new FileResumeStore(resume).PathFor(BigTorrent)));

        (long secondDownload, int reads) = await RunOnDiskAsync(temp.Path, resume, withSeeder: false);

        Assert.Equal(0, secondDownload);                     // nothing to fetch...
        Assert.InRange(reads, 1, 8);                         // ...and only a spot check was read, not all 40 pieces
        Assert.Equal(BigContent, await File.ReadAllBytesAsync(Path.Combine(temp.Path, "big.bin")));
    }

    [Fact]
    public async Task AFileTouchedBehindOurBackInvalidatesTheResumeRecord()
    {
        using var temp = new TempDirectory();
        string resume = Path.Combine(temp.Path, "resume");
        await RunOnDiskAsync(temp.Path, resume, withSeeder: true);

        string file = Path.Combine(temp.Path, "big.bin");
        File.SetLastWriteTimeUtc(file, File.GetLastWriteTimeUtc(file).AddHours(1));

        (long downloaded, int reads) = await RunOnDiskAsync(temp.Path, resume, withSeeder: false);

        Assert.Equal(0, downloaded);
        Assert.Equal(40, reads);                             // the record no longer applied, so every piece was hashed
    }

    [Fact]
    public async Task CorruptionThatKeepsTheSameTimestampIsStillCaughtAndRepaired()
    {
        using var temp = new TempDirectory();
        string resume = Path.Combine(temp.Path, "resume");
        await RunOnDiskAsync(temp.Path, resume, withSeeder: true);

        // Damage the start of piece 0 and put the timestamp back: size and time both match the saved fingerprint.
        string file = Path.Combine(temp.Path, "big.bin");
        DateTime original = File.GetLastWriteTimeUtc(file);
        await using (var stream = new FileStream(file, FileMode.Open, FileAccess.Write))
            await stream.WriteAsync(new byte[100]);
        File.SetLastWriteTimeUtc(file, original);

        (long downloaded, _) = await RunOnDiskAsync(temp.Path, resume, withSeeder: true);

        Assert.Equal(16384, downloaded);                     // exactly the damaged piece was fetched again
        Assert.Equal(BigContent, await File.ReadAllBytesAsync(file));
    }
}

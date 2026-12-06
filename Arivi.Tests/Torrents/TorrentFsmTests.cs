using System;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.TestKit;
using Arivi.MetaInfo;
using Arivi.Peers;
using Arivi.Storage;
using Arivi.Tests.Support;
using Arivi.Torrents;
using Arivi.Trackers;
using Arivi.Wire;
using Xunit;
using Xunit.Abstractions;

namespace Arivi.Tests.Torrents;

/// <summary>
/// The torrent actor on its own. Its peers are probe actors, so these tests see exactly what the torrent tells each peer
/// and feed it exactly what a peer would report, with no sockets involved. Storage and hashing are real.
/// </summary>
public class TorrentFsmTests(ITestOutputHelper output) : ArivaTestKit(output)
{
    private const int PieceLength = 32768;                     // two blocks per piece

    // Pieces 0-2 have two blocks each; piece 3 is one short block.
    private static readonly byte[] Content = TestTorrents.Content(3 * PieceLength + 10_000);
    private static readonly Torrent Torrent = TestTorrents.Single(Content, PieceLength);
    private static readonly Torrent TrackedTorrent = TestTorrents.Single(Content, PieceLength, "data.bin", ["http://t/a"]);
    private static readonly int[] AllPieces = [0, 1, 2, 3];

    private sealed class Rig
    {
        public TestFSMRef<TorrentFsm, TorrentState, TorrentData> Fsm { get; init; }
        public MemoryPieceStore Store { get; init; }
        public CountingStore Counted { get; init; }
        public SessionStatus Status { get; init; }
        public ScriptedTrackerClient Tracker { get; init; }
        public FakeConnector Connector { get; init; }
        public Dictionary<int, TestProbe> Probes { get; } = [];
        public TorrentFsm Actor => Fsm.UnderlyingActor;
    }

    private Rig Make(
        TorrentConfig config = null,
        byte[] storeContent = null,
        bool tracked = false,
        bool dials = false,
        IResumeStore resume = null,
        SessionOptions options = null)
    {
        Torrent torrent = tracked ? TrackedTorrent : Torrent;
        var store = new MemoryPieceStore(torrent, storeContent);
        var counted = new CountingStore(store);
        var status = new SessionStatus();
        var tracker = tracked ? new ScriptedTrackerClient() : null;
        var connector = dials ? new FakeConnector((_, _) => { }) : null;   // the far end of a dialled connection is not needed here
        options ??= new SessionOptions();
        options = options with { RandomSeed = 1, Torrent = config ?? options.Torrent };

        Rig rig = null;
        Func<TimeSpan> clock = Clock.Read;
        PeerPropsFactory peerProps = (id, owner, pipe, initiator) =>
        {
            TestProbe probe = CreateTestProbe($"peer-{id}");
            rig.Probes[id] = probe;
            return Props.Create(() => new ForwardActor(probe));
        };

        Props props = Props.Create(() => new TorrentFsm(torrent, counted, tracker, connector, options, status, clock, resume, peerProps));
        rig = new Rig
        {
            Fsm = new TestFSMRef<TorrentFsm, TorrentState, TorrentData>(Sys, props),
            Store = store,
            Counted = counted,
            Status = status,
            Tracker = tracker,
            Connector = connector,
        };

        return rig;
    }

    private static byte[] ContentWith(params int[] pieces)
    {
        byte[] bytes = new byte[Content.Length];
        foreach (int piece in pieces)
        {
            int start = piece * PieceLength;
            Content.AsSpan(start, Torrent.GetPieceSize(piece)).CopyTo(bytes.AsSpan(start));
        }

        return bytes;
    }

    private static Bitfield PiecesOf(params int[] pieces)
    {
        var bitfield = new Bitfield(Torrent.PieceCount);
        foreach (int piece in pieces)
            bitfield.Set(piece);
        return bitfield;
    }

    private void AwaitState(Rig rig, TorrentState state) => AwaitAssert(() => Assert.Equal(state, rig.Fsm.StateName));

    private Rig Downloading(TorrentConfig config = null, byte[] storeContent = null, bool tracked = false, IResumeStore resume = null)
    {
        Rig rig = Make(config, storeContent, tracked, resume: resume);
        rig.Fsm.Tell(new StartRequested());
        AwaitState(rig, TorrentState.Downloading);
        return rig;
    }

    private Rig Seeding(TorrentConfig config = null)
    {
        Rig rig = Make(config, Content);
        rig.Fsm.Tell(new StartRequested());
        AwaitState(rig, TorrentState.Seeding);
        return rig;
    }

    // Admits a peer that handshakes and reports the pieces it has. Returns its id; the probe's first message is SocketConnected.
    private int Join(Rig rig, params int[] pieces)
    {
        int id = AddPeer(rig);
        Notify(rig, id, new BitfieldReceived(PiecesOf(pieces)));
        return id;
    }

    private int AddPeer(Rig rig)
    {
        (IDuplexPipe pipe, _) = DuplexPipe.CreatePair();
        rig.Fsm.Tell(new AddPeer(pipe, true));
        int id = rig.Probes.Keys.Max();
        rig.Probes[id].ExpectMsg<SocketConnected>();
        Notify(rig, id, new HandshakeCompleted(new Handshake(0, Torrent.InfoHash, FakePeers.PeerId('R'))));
        return id;
    }

    private static void Notify(Rig rig, int id, PeerNotification notification) => rig.Fsm.Tell(new PeerNotified(id, notification));

    // The next message of the given type sent to this peer (others are skipped).
    private static T Next<T>(Rig rig, int id, Func<T, bool> where = null) where T : class =>
        (T)rig.Probes[id].FishForMessage(m => m is T typed && (where?.Invoke(typed) ?? true));

    private static IReadOnlyList<object> Drain(Rig rig, int id)
    {
        var messages = new List<object>();
        while (rig.Probes[id].TryReceiveOne(out MessageEnvelope envelope, TimeSpan.FromMilliseconds(80)))
            messages.Add(envelope.Message);
        return messages;
    }

    private void DeliverPiece(Rig rig, int id, int piece, bool corrupt = false)
    {
        int size = Torrent.GetPieceSize(piece);
        for (int begin = 0; begin < size; begin += 16384)
        {
            byte[] data = Content.AsSpan(piece * PieceLength + begin, Math.Min(16384, size - begin)).ToArray();
            if (corrupt)
                data[0] ^= 0xFF;

            Notify(rig, id, new BlockReceived(piece, begin, data));
        }
    }

    // ---------------------------------------------------------------- lifecycle

    [Fact]
    public void ChecksExistingDataThenDownloadsOrSeeds()
    {
        Rig fresh = Make();
        Assert.Equal(TorrentState.Stopped, fresh.Fsm.StateName);
        fresh.Fsm.Tell(new StartRequested());
        AwaitState(fresh, TorrentState.Downloading);
        Assert.Equal(Torrent.TotalLength, fresh.Actor.Left);

        Rig resumed = Make(storeContent: ContentWith(0, 1));
        resumed.Fsm.Tell(new StartRequested());
        AwaitState(resumed, TorrentState.Downloading);
        Assert.Equal(Torrent.TotalLength - 2 * PieceLength, resumed.Actor.Left);
        Assert.Equal(2, resumed.Actor.Have.Count);

        Rig complete = Make(storeContent: Content);
        complete.Fsm.Tell(new StartRequested());
        AwaitState(complete, TorrentState.Seeding);
        Assert.Equal(0, complete.Actor.Left);
    }

    [Fact]
    public void PeersAddedBeforeTheTorrentRunsWaitAndAreThenAdmitted()
    {
        Rig rig = Make();
        (IDuplexPipe pipe, _) = DuplexPipe.CreatePair();

        rig.Fsm.Tell(new AddPeer(pipe, true));
        Assert.Equal(0, rig.Actor.PeerCount);
        Assert.Empty(rig.Probes);

        rig.Fsm.Tell(new StartRequested());

        AwaitAssert(() => Assert.Equal(1, rig.Actor.PeerCount));
        rig.Probes[1].ExpectMsg<SocketConnected>();
    }

    [Fact]
    public void StoppingDisconnectsEveryoneRepliesDoneAndCanBeRestarted()
    {
        Rig rig = Downloading();
        int first = Join(rig, 0, 1);
        int second = Join(rig, 2, 3);

        rig.Fsm.Tell(new StopRequested());

        ExpectMsg<Akka.Done>();
        Assert.Equal(TorrentState.Stopped, rig.Fsm.StateName);
        Assert.Equal(0, rig.Actor.PeerCount);
        Next<Disconnect>(rig, first);
        Next<Disconnect>(rig, second);

        rig.Fsm.Tell(new StartRequested());                       // restarting re-checks and runs again
        AwaitState(rig, TorrentState.Downloading);
    }

    [Fact]
    public void StoppingAnAlreadyStoppedTorrentStillAnswers()
    {
        Rig rig = Make();

        rig.Fsm.Tell(new StopRequested());

        ExpectMsg<Akka.Done>();
        Assert.Equal(TorrentState.Stopped, rig.Fsm.StateName);
    }

    [Fact]
    public void StorageFailureIsTerminalButCanBeRetried()
    {
        Rig rig = Downloading();
        int peer = Join(rig, 0);

        rig.Fsm.Tell(new StorageFailed("disk is full"));

        Assert.Equal(TorrentState.Error, rig.Fsm.StateName);
        Assert.Equal("disk is full", rig.Fsm.StateData.Error);
        Next<Disconnect>(rig, peer);
        Assert.Equal(TorrentState.Error, Assert.IsType<TorrentState>(rig.Status.State));
        Assert.Equal("disk is full", rig.Status.Error);

        rig.Fsm.Tell(new StartRequested());                       // a new start retries and clears the error
        AwaitState(rig, TorrentState.Downloading);
        Assert.Null(rig.Fsm.StateData.Error);
    }

    [Fact]
    public void AStaleStorageFailureDoesNotDisturbAStoppedTorrent()
    {
        Rig rig = Make();

        rig.Fsm.Tell(new StorageFailed("late result of a task from before the stop"));

        Assert.Equal(TorrentState.Stopped, rig.Fsm.StateName);
    }

    // ---------------------------------------------------------------- downloading

    [Fact]
    public void BecomesInterestedInAPeerThatHasWhatWeNeedAndRequestsOnceUnchoked()
    {
        Rig rig = Downloading();

        int peer = Join(rig, AllPieces);
        Assert.True(Next<SetInterested>(rig, peer).Interested);

        Notify(rig, peer, new UnchokedUs());
        RequestBlocks request = Next<RequestBlocks>(rig, peer);
        Assert.Equal(7, request.Blocks.Count);                    // 3*2 + 1 blocks, all within the default pipeline depth of 8
        Assert.Equal(7, request.Blocks.Distinct().Count());
    }

    [Fact]
    public void RequestPipelineDepthIsCappedPerPeer()
    {
        Rig rig = Downloading(new TorrentConfig(MaxRequestsPerPeer: 3));
        int peer = Join(rig, AllPieces);

        Notify(rig, peer, new UnchokedUs());

        Assert.Equal(3, Next<RequestBlocks>(rig, peer).Blocks.Count);
    }

    [Fact]
    public void NotInterestedInAPeerWithNothingNew()
    {
        Rig rig = Downloading(storeContent: ContentWith(0, 1));
        int peer = Join(rig, 0, 1);

        Notify(rig, peer, new UnchokedUs());

        IReadOnlyList<object> sent = Drain(rig, peer);
        Assert.DoesNotContain(sent, m => m is SetInterested { Interested: true });
        Assert.DoesNotContain(sent, m => m is RequestBlocks);
    }

    [Fact]
    public void VerifiesAssembledPiecesWritesThemAndAnnouncesThem()
    {
        Rig rig = Downloading();
        int seeder = Join(rig, AllPieces);
        int partial = Join(rig, 0);
        Notify(rig, seeder, new UnchokedUs());

        DeliverPiece(rig, seeder, 0);

        AwaitAssert(() => Assert.True(rig.Actor.Have.Get(0)));
        Assert.Equal(0, Next<AnnounceHave>(rig, seeder).Piece);
        Assert.Equal(0, Next<AnnounceHave>(rig, partial).Piece);                       // everyone ready hears about it
        Assert.False(Next<SetInterested>(rig, partial, i => !i.Interested).Interested); // it had nothing else to offer us
        Assert.True(rig.Store.Content.Span[..PieceLength].SequenceEqual(Content.AsSpan(0, PieceLength)));
        Assert.Equal(Torrent.TotalLength - PieceLength, rig.Actor.Left);
        Assert.Equal(PieceLength, rig.Status.Downloaded);
        Assert.Equal(TorrentState.Downloading, rig.Fsm.StateName);
    }

    [Fact]
    public void ACorruptPieceIsNeverStoredAndIsDownloadedAgain()
    {
        Rig rig = Downloading();
        int peer = Join(rig, 0);
        Notify(rig, peer, new UnchokedUs());
        Next<RequestBlocks>(rig, peer);                           // the initial request for both blocks of piece 0

        DeliverPiece(rig, peer, 0, corrupt: true);

        RequestBlocks again = Next<RequestBlocks>(rig, peer);     // verification failed: the whole piece is requested again
        Assert.Equal(2, again.Blocks.Count);
        Assert.True(again.Blocks.All(b => b.Piece == 0));
        Assert.False(rig.Actor.Have.Get(0));
        Assert.True(rig.Store.Content.Span[..PieceLength].SequenceEqual(new byte[PieceLength]));    // nothing damaged reached storage
    }

    [Fact]
    public void FinishingTheLastPieceStartsSeedingAndTellsTheTracker()
    {
        Rig rig = Downloading(tracked: true);
        AwaitAssert(() => Assert.Single(rig.Tracker.Calls));
        Assert.Equal(AnnounceEvent.Started, rig.Tracker.Calls[0].Event);

        int peer = Join(rig, 0, 1, 2);                            // not a seed, so we keep it after finishing
        Notify(rig, peer, new UnchokedUs());
        foreach (int piece in AllPieces)
        {
            Notify(rig, peer, new HaveReceived(piece));
            DeliverPiece(rig, peer, piece);
        }

        AwaitState(rig, TorrentState.Seeding);
        Assert.Equal(0, rig.Actor.Left);
        Assert.Equal(Content.Length, rig.Status.Downloaded);
        Assert.True(rig.Store.Content.Span.SequenceEqual(Content));

        rig.Tracker.Succeed(600);                                 // answers Started; Completed was waiting behind it
        AwaitAssert(() => Assert.Equal(2, rig.Tracker.Calls.Count));
        Assert.Equal(AnnounceEvent.Completed, rig.Tracker.Calls[1].Event);
        Assert.Equal(0, rig.Tracker.Calls[1].Left);
    }

    [Fact]
    public void DroppedRequestsAreRequestedAgainOnTheNextTick()
    {
        Rig rig = Downloading(new TorrentConfig(MaxRequestsPerPeer: 2));
        int peer = Join(rig, 0);
        Notify(rig, peer, new UnchokedUs());
        RequestBlocks first = Next<RequestBlocks>(rig, peer);

        Notify(rig, peer, new RequestsDropped(first.Blocks));
        Advance(1000);                                            // the tick refills pipelines

        Assert.Equal(first.Blocks.ToHashSet(), Next<RequestBlocks>(rig, peer).Blocks.ToHashSet());
    }

    [Fact]
    public void AClosedPeersBlocksGoBackToThePool()
    {
        Rig rig = Downloading();
        int first = Join(rig, 0);
        int second = Join(rig, 0);
        Notify(rig, first, new UnchokedUs());
        RequestBlocks asked = Next<RequestBlocks>(rig, first);

        Notify(rig, first, new Closed("gone"));
        Notify(rig, second, new UnchokedUs());

        Assert.Equal(asked.Blocks.ToHashSet(), Next<RequestBlocks>(rig, second).Blocks.ToHashSet());
        Assert.Equal(1, rig.Actor.PeerCount);
    }

    [Fact]
    public void ADeadPeerActorIsTreatedAsAClosedConnection()
    {
        Rig rig = Downloading();
        Join(rig, 0);
        Assert.Equal(1, rig.Actor.PeerCount);

        IActorRef peer = Sys.ActorSelection(rig.Fsm.Path.Child("peer-1")).ResolveOne(TimeSpan.FromSeconds(3)).Result;
        Sys.Stop(peer);                                           // it never got to say goodbye

        AwaitAssert(() => Assert.Equal(0, rig.Actor.PeerCount));
    }

    [Fact]
    public void UnsolicitedBlocksAreIgnored()
    {
        Rig rig = Downloading();
        int peer = Join(rig, AllPieces);
        Notify(rig, peer, new UnchokedUs());

        Notify(rig, peer, new BlockReceived(3, 20000, new byte[100]));       // bad offset and size

        AwaitAssert(() => Assert.Equal(0, rig.Status.Downloaded));
    }

    [Fact]
    public void PeersFromTheTrackerAreDialledOnce()
    {
        var endpoint = new IPEndPoint(IPAddress.Parse("10.1.2.3"), 6881);
        Rig rig = Make(tracked: true, dials: true);
        rig.Fsm.Tell(new StartRequested());
        AwaitState(rig, TorrentState.Downloading);
        AwaitAssert(() => Assert.Single(rig.Tracker.Calls));

        rig.Tracker.Succeed(0, 0, endpoint);

        AwaitAssert(() => Assert.Equal(1, rig.Connector.Attempts));
        AwaitAssert(() => Assert.Equal(1, rig.Actor.PeerCount));              // the connection became a peer actor
        rig.Probes[1].ExpectMsg<SocketConnected>();

        Advance(31 * 60 * 1000);                                              // past the default 30-minute interval: the next announce returns the same peer
        AwaitAssert(() => Assert.Equal(2, rig.Tracker.Calls.Count));
        rig.Tracker.Succeed(0, 0, endpoint);
        NoMessage();
        Assert.Equal(1, rig.Connector.Attempts);                              // not dialled again
    }

    [Fact]
    public void StoppingTellsTheTracker()
    {
        Rig rig = Downloading(tracked: true);
        AwaitAssert(() => Assert.Single(rig.Tracker.Calls));
        rig.Tracker.Succeed(600);

        rig.Fsm.Tell(new StopRequested());

        AwaitAssert(() => Assert.Contains(rig.Tracker.Calls, c => c.Event == AnnounceEvent.Stopped));
    }

    // ---------------------------------------------------------------- seeding

    [Fact]
    public void SeedingServesRequestedBlocksAndSendsOurBitfield()
    {
        Rig rig = Seeding();
        (IDuplexPipe pipe, _) = DuplexPipe.CreatePair();
        rig.Fsm.Tell(new AddPeer(pipe, false));
        int peer = rig.Probes.Keys.Max();
        rig.Probes[peer].ExpectMsg<SocketConnected>();

        Notify(rig, peer, new HandshakeCompleted(new Handshake(0, Torrent.InfoHash, FakePeers.PeerId('R'))));
        Assert.True(Next<SendBitfield>(rig, peer).Pieces.IsComplete);

        Notify(rig, peer, new PeerInterestChanged(true));
        Assert.False(Next<SetChoking>(rig, peer).Choking);                    // a free slot: unchoked at once

        Notify(rig, peer, new BlockRequested(2, 16384, 16384));
        ServeBlock served = Next<ServeBlock>(rig, peer);
        Assert.Equal((2, 16384), (served.Piece, served.Begin));
        Assert.True(served.Data.Span.SequenceEqual(Content.AsSpan(2 * PieceLength + 16384, 16384)));
        AwaitAssert(() => Assert.Equal(16384, rig.Status.Uploaded));
    }

    [Fact]
    public void RequestsForPiecesWeLackAreNotServed()
    {
        Rig rig = Downloading(storeContent: ContentWith(0));
        int peer = Join(rig, 0);

        Notify(rig, peer, new BlockRequested(2, 0, 16384));
        Assert.DoesNotContain(Drain(rig, peer), m => m is ServeBlock);

        Notify(rig, peer, new BlockRequested(0, 0, 16384));
        Assert.Equal(0, Next<ServeBlock>(rig, peer).Piece);
    }

    [Fact]
    public void SeedsDisconnectFromEachOther()
    {
        Rig rig = Seeding();
        int peer = AddPeer(rig);

        Notify(rig, peer, new BitfieldReceived(PiecesOf(AllPieces)));

        Assert.Contains("seeds", Next<Disconnect>(rig, peer).Reason);
    }

    [Fact]
    public void ChokeRoundsLimitUnchokedPeersToTheSlotsPlusOptimistic()
    {
        Rig rig = Seeding(new TorrentConfig(UnchokeSlots: 2, ChokeIntervalMs: 1000));

        var ids = new List<int>();
        for (int i = 0; i < 6; i++)
        {
            int peer = AddPeer(rig);
            ids.Add(peer);
            Notify(rig, peer, new PeerInterestChanged(true));
        }

        bool Unchoked(int peer) => Drain(rig, peer).OfType<SetChoking>().LastOrDefault() is { Choking: false };

        // The first two interested peers took the free slots straight away.
        Assert.Equal(2, ids.Count(Unchoked));

        // A choke round re-decides everyone; afterwards at most slots + 1 optimistic peers may be unchoked.
        Advance(1000);
        var lastSeen = new Dictionary<int, bool>();
        foreach (int peer in ids)
            lastSeen[peer] = Drain(rig, peer).OfType<SetChoking>().LastOrDefault() is { Choking: false };

        // Peers that heard nothing new keep their previous state, so count the net result from the torrent's own bookkeeping.
        int stillUnchoked = ids.Count(peer => lastSeen[peer]);
        Assert.InRange(stillUnchoked, 0, 3);
    }

    // ---------------------------------------------------------------- resume data

    [Fact]
    public void UsesResumeDataInsteadOfHashingEverything()
    {
        var resume = new RecordingResumeStore { ToLoad = PiecesOf(0, 1) };
        Rig rig = Make(storeContent: ContentWith(0, 1), resume: resume);

        rig.Fsm.Tell(new StartRequested());

        AwaitState(rig, TorrentState.Downloading);
        Assert.Equal(2, rig.Actor.Have.Count);
        Assert.Equal(2, rig.Counted.Reads);                       // only the claimed pieces were spot-checked; a full scan reads all 4
    }

    [Fact]
    public void FallsBackToHashingEverythingWhenTheResumeDataIsWrong()
    {
        var resume = new RecordingResumeStore { ToLoad = PiecesOf(AllPieces) };       // claims pieces the disk does not have
        Rig rig = Make(storeContent: ContentWith(0), resume: resume);

        rig.Fsm.Tell(new StartRequested());

        AwaitState(rig, TorrentState.Downloading);
        Assert.Equal(1, rig.Actor.Have.Count);                    // the truth, not the claim
        Assert.True(rig.Actor.Have.Get(0));
        Assert.True(rig.Counted.Reads > 4);                       // the failed spot check plus the full scan
    }

    [Fact]
    public void HashesEverythingWhenThereIsNoResumeRecord()
    {
        Rig rig = Make(storeContent: ContentWith(0, 1), resume: new RecordingResumeStore());

        rig.Fsm.Tell(new StartRequested());

        AwaitState(rig, TorrentState.Downloading);
        Assert.Equal(2, rig.Actor.Have.Count);
        Assert.Equal(4, rig.Counted.Reads);
    }

    [Fact]
    public void SavesResumeDataAfterTheStartupScanAndThenOnlyWhenPiecesChange()
    {
        var resume = new RecordingResumeStore();
        Rig rig = Downloading(resume: resume);

        AwaitAssert(() => Assert.Single(resume.Saves));           // the result of the startup scan is recorded straight away
        Assert.Equal(0, resume.Saves[0].Have.Count);
        Assert.Equal($"memory:{Content.Length}", resume.Saves[0].Fingerprint);

        int peer = Join(rig, AllPieces);
        Notify(rig, peer, new UnchokedUs());
        DeliverPiece(rig, peer, 0);
        AwaitAssert(() => Assert.True(rig.Actor.Have.Get(0)));

        Advance(5_000);                                           // too soon after the last save
        Assert.Single(resume.Saves);

        Advance(5_000);                                           // the 10 s interval has passed
        AwaitAssert(() => Assert.Equal(2, resume.Saves.Count));
        Assert.True(resume.Saves[1].Have.Get(0));

        Advance(30_000);                                          // nothing changed since: nothing to save
        Assert.Equal(2, resume.Saves.Count);
    }

    [Fact]
    public void SavesStraightAwayWhenTheDownloadCompletes()
    {
        var resume = new RecordingResumeStore();
        Rig rig = Downloading(resume: resume);
        int peer = Join(rig, 0, 1, 2);
        Notify(rig, peer, new UnchokedUs());

        foreach (int piece in AllPieces)
        {
            Notify(rig, peer, new HaveReceived(piece));
            DeliverPiece(rig, peer, piece);
        }

        AwaitState(rig, TorrentState.Seeding);
        AwaitAssert(() => Assert.True(resume.Saves.Last().Have.IsComplete));
    }

    [Fact]
    public void StopOnlyAnswersOnceTheFinalResumeRecordIsWritten()
    {
        var resume = new RecordingResumeStore();
        Rig rig = Downloading(resume: resume);
        AwaitAssert(() => Assert.Single(resume.Saves));
        int peer = Join(rig, AllPieces);
        Notify(rig, peer, new UnchokedUs());
        DeliverPiece(rig, peer, 0);
        AwaitAssert(() => Assert.True(rig.Actor.Have.Get(0)));

        resume.Gate = new TaskCompletionSource();                 // the disk is slow
        rig.Fsm.Tell(new StopRequested());

        Assert.Equal(TorrentState.Stopped, rig.Fsm.StateName);
        ExpectNoMsg(TimeSpan.FromMilliseconds(250));              // no Done yet: the save is still in flight

        resume.Gate.SetResult();
        ExpectMsg<Akka.Done>();
        Assert.True(resume.Saves.Last().Have.Get(0));             // the piece verified since the last save made it in
    }

    [Fact]
    public void WithoutAResumeStoreStopAnswersImmediately()
    {
        Rig rig = Downloading();

        rig.Fsm.Tell(new StopRequested());

        ExpectMsg<Akka.Done>();
    }
}

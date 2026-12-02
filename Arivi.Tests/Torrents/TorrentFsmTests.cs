using System;
using System.Collections.Generic;
using System.Linq;
using Arivi.MetaInfo;
using Arivi.Peers;
using Arivi.Tests.Support;
using Arivi.Torrents;
using Arivi.Trackers;
using Arivi.Wire;
using Xunit;

namespace Arivi.Tests.Torrents;

public class TorrentFsmTests
{
    private const int PieceLength = 32768;                     // two blocks per piece
    private static readonly byte[] Content = TestTorrents.Content(3 * PieceLength + 10_000);   // pieces 0-2: 2 blocks, piece 3: 1 short block
    private static readonly Torrent Torrent = TestTorrents.Single(Content, PieceLength);

    private sealed class Rig
    {
        public Rig(TorrentConfig config = null) =>
            Fsm = new TorrentFsm(Torrent, config ?? new TorrentConfig(), new Random(5));

        public TorrentFsm Fsm { get; }
        public long Now { get; set; }

        public List<TorrentCommand> Do(TorrentEvent input)
        {
            var commands = new List<TorrentCommand>();
            Fsm.Handle(input, Now, commands);
            return commands;
        }

        public List<TorrentCommand> Notify(int peer, PeerNotification notification) => Do(new PeerNotified(peer, notification));

        public List<TorrentCommand> Tick(long advanceMs)
        {
            Now += advanceMs;
            var commands = new List<TorrentCommand>();
            Fsm.Tick(Now, commands);
            return commands;
        }

        public Rig Downloading(params int[] alreadyHave)
        {
            Do(new StartRequested());
            Do(new HashCheckFinished(PiecesOf(alreadyHave)));
            return this;
        }

        // A peer that connected, handshook and told us what it has.
        public List<TorrentCommand> Join(int peer, params int[] pieces)
        {
            Do(new PeerJoined(peer));
            Notify(peer, new HandshakeCompleted(new Handshake(0, Torrent.InfoHash, FakePeers.PeerId('R'))));
            return Notify(peer, new BitfieldReceived(PiecesOf(pieces)));
        }

        public static IEnumerable<PeerInput> InputsFor(IEnumerable<TorrentCommand> commands, int peer) =>
            commands.OfType<SendToPeer>().Where(c => c.PeerId == peer).Select(c => c.Input);

        // Delivers both blocks of a piece (or the single block of the last piece) as if peer 1 sent them.
        public List<TorrentCommand> DeliverPiece(int peer, int piece)
        {
            var all = new List<TorrentCommand>();
            int size = Torrent.GetPieceSize(piece);
            for (int begin = 0; begin < size; begin += 16384)
            {
                int length = Math.Min(16384, size - begin);
                ReadOnlyMemory<byte> data = Content.AsMemory(piece * PieceLength + begin, length);
                all.AddRange(Notify(peer, new BlockReceived(piece, begin, data)));
            }

            return all;
        }
    }

    private static Bitfield PiecesOf(params int[] pieces)
    {
        var bitfield = new Bitfield(Torrent.PieceCount);
        foreach (int piece in pieces)
            bitfield.Set(piece);
        return bitfield;
    }

    private static readonly int[] AllPieces = [0, 1, 2, 3];

    // ---------------------------------------------------------------- lifecycle

    [Fact]
    public void StartsByCheckingExistingDataThenDownloadsOrSeeds()
    {
        var fresh = new Rig();
        Assert.Equal(TorrentState.Stopped, fresh.Fsm.State);
        Assert.IsType<BeginHashCheck>(Assert.Single(fresh.Do(new StartRequested())));
        Assert.Equal(TorrentState.Checking, fresh.Fsm.State);

        List<TorrentCommand> started = fresh.Do(new HashCheckFinished(PiecesOf()));
        Assert.Equal(TorrentState.Downloading, fresh.Fsm.State);
        Assert.Equal(AnnounceEvent.Started, Assert.IsType<NotifyTracker>(Assert.Single(started)).Event);
        Assert.Equal(Torrent.TotalLength, fresh.Fsm.Left);

        var resumed = new Rig();
        resumed.Do(new StartRequested());
        resumed.Do(new HashCheckFinished(PiecesOf(0, 1)));
        Assert.Equal(TorrentState.Downloading, resumed.Fsm.State);
        Assert.Equal(Torrent.TotalLength - 2 * PieceLength, resumed.Fsm.Left);

        var complete = new Rig();
        complete.Do(new StartRequested());
        complete.Do(new HashCheckFinished(PiecesOf(AllPieces)));
        Assert.Equal(TorrentState.Seeding, complete.Fsm.State);
        Assert.Equal(0, complete.Fsm.Left);
    }

    [Fact]
    public void PeersThatJoinWhileNotRunningAreTurnedAway()
    {
        var rig = new Rig();

        List<TorrentCommand> commands = rig.Do(new PeerJoined(1));

        Assert.IsType<Disconnect>(Assert.Single(Rig.InputsFor(commands, 1)));
        Assert.Equal(0, rig.Fsm.PeerCount);
    }

    [Fact]
    public void StoppingDisconnectsEveryoneAndTellsTheTracker()
    {
        Rig rig = new Rig().Downloading();
        rig.Join(1, 0, 1);
        rig.Join(2, 2, 3);

        List<TorrentCommand> commands = rig.Do(new StopRequested());

        Assert.Equal(TorrentState.Stopped, rig.Fsm.State);
        Assert.IsType<Disconnect>(Assert.Single(Rig.InputsFor(commands, 1)));
        Assert.IsType<Disconnect>(Assert.Single(Rig.InputsFor(commands, 2)));
        Assert.Equal(AnnounceEvent.Stopped, commands.OfType<NotifyTracker>().Single().Event);
        Assert.Equal(0, rig.Fsm.PeerCount);

        Assert.IsType<BeginHashCheck>(Assert.Single(rig.Do(new StartRequested())));     // can be restarted
    }

    [Fact]
    public void StorageFailureIsTerminal()
    {
        Rig rig = new Rig().Downloading();
        rig.Join(1, 0);

        List<TorrentCommand> commands = rig.Do(new StorageFailed("disk is full"));

        Assert.Equal(TorrentState.Error, rig.Fsm.State);
        Assert.Equal("disk is full", rig.Fsm.Error);
        Assert.Equal("disk is full", commands.OfType<ReportError>().Single().Message);
        Assert.IsType<Disconnect>(Assert.Single(Rig.InputsFor(commands, 1)));
        Assert.IsType<BeginHashCheck>(Assert.Single(rig.Do(new StartRequested())));     // a new start clears the error
        Assert.Null(rig.Fsm.Error);
    }

    // ---------------------------------------------------------------- downloading

    [Fact]
    public void BecomesInterestedInAPeerThatHasWhatWeNeedAndRequestsOnceUnchoked()
    {
        Rig rig = new Rig().Downloading();

        List<TorrentCommand> joined = rig.Join(1, AllPieces);
        Assert.True(Assert.IsType<SetInterested>(Assert.Single(Rig.InputsFor(joined, 1))).Interested);

        List<TorrentCommand> unchoked = rig.Notify(1, new UnchokedUs());
        var request = Assert.IsType<RequestBlocks>(Assert.Single(Rig.InputsFor(unchoked, 1)));
        Assert.Equal(7, request.Blocks.Count);                                     // 3*2 + 1 blocks, all fit in the default depth of 8
        Assert.Equal(request.Blocks.Count, request.Blocks.Distinct().Count());
    }

    [Fact]
    public void RequestPipelineDepthIsCappedPerPeer()
    {
        Rig rig = new Rig(new TorrentConfig(MaxRequestsPerPeer: 3)).Downloading();
        rig.Join(1, AllPieces);

        var request = Assert.IsType<RequestBlocks>(Assert.Single(Rig.InputsFor(rig.Notify(1, new UnchokedUs()), 1)));

        Assert.Equal(3, request.Blocks.Count);
    }

    [Fact]
    public void NotInterestedInAPeerWithNothingNew()
    {
        Rig rig = new Rig().Downloading(0, 1);

        List<TorrentCommand> joined = rig.Join(1, 0, 1);

        Assert.Empty(Rig.InputsFor(joined, 1).OfType<SetInterested>());
        Assert.Empty(Rig.InputsFor(rig.Notify(1, new UnchokedUs()), 1));
    }

    [Fact]
    public void AssemblesBlocksIntoAPieceAndAsksForItToBeVerified()
    {
        Rig rig = new Rig().Downloading();
        rig.Join(1, AllPieces);
        rig.Notify(1, new UnchokedUs());

        List<TorrentCommand> commands = rig.DeliverPiece(1, 0);

        VerifyAndStore verify = commands.OfType<VerifyAndStore>().Single();
        Assert.Equal(0, verify.Piece);
        Assert.Equal(PieceLength, verify.Length);
        Assert.True(verify.Buffer.AsSpan(0, verify.Length).SequenceEqual(Content.AsSpan(0, PieceLength)));
        Assert.Equal(PieceLength, rig.Fsm.Downloaded);
        System.Buffers.ArrayPool<byte>.Shared.Return(verify.Buffer);
    }

    [Fact]
    public void AVerifiedPieceIsAnnouncedAndCountsTowardsCompletion()
    {
        Rig rig = new Rig().Downloading();
        rig.Join(1, AllPieces);
        rig.Join(2, 0);
        rig.Notify(1, new UnchokedUs());
        System.Buffers.ArrayPool<byte>.Shared.Return(rig.DeliverPiece(1, 0).OfType<VerifyAndStore>().Single().Buffer);

        List<TorrentCommand> stored = rig.Do(new PieceStored(0, Ok: true));

        Assert.True(rig.Fsm.Have.Get(0));
        Assert.Equal(Torrent.TotalLength - PieceLength, rig.Fsm.Left);
        Assert.Equal(0, Assert.IsType<AnnounceHave>(Assert.Single(Rig.InputsFor(stored, 1).OfType<AnnounceHave>())).Piece);
        Assert.Single(Rig.InputsFor(stored, 2).OfType<AnnounceHave>());            // everyone ready hears about it
        Assert.False(Rig.InputsFor(stored, 2).OfType<SetInterested>().Any(i => i.Interested));
        Assert.Equal(TorrentState.Downloading, rig.Fsm.State);
    }

    [Fact]
    public void FinishingTheLastPieceStartsSeedingAndTellsTheTracker()
    {
        Rig rig = new Rig().Downloading();
        rig.Join(1, 0, 1, 2);                              // not a seed, so it is kept after we finish
        rig.Notify(1, new UnchokedUs());

        var commands = new List<TorrentCommand>();
        foreach (int piece in new[] { 0, 1, 2, 3 })
        {
            rig.Notify(1, new HaveReceived(piece));
            foreach (VerifyAndStore verify in rig.DeliverPiece(1, piece).OfType<VerifyAndStore>())
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(verify.Buffer);
                commands.AddRange(rig.Do(new PieceStored(verify.Piece, Ok: true)));
            }
        }

        Assert.Equal(TorrentState.Seeding, rig.Fsm.State);
        Assert.Equal(0, rig.Fsm.Left);
        Assert.Equal(AnnounceEvent.Completed, commands.OfType<NotifyTracker>().Single().Event);
        Assert.Equal(Content.Length, rig.Fsm.Downloaded);
    }

    [Fact]
    public void ACorruptPieceIsDownloadedAgain()
    {
        Rig rig = new Rig().Downloading();
        rig.Join(1, 0);
        rig.Notify(1, new UnchokedUs());
        System.Buffers.ArrayPool<byte>.Shared.Return(rig.DeliverPiece(1, 0).OfType<VerifyAndStore>().Single().Buffer);

        List<TorrentCommand> failed = rig.Do(new PieceStored(0, Ok: false));

        Assert.False(rig.Fsm.Have.Get(0));
        var request = Assert.IsType<RequestBlocks>(Assert.Single(Rig.InputsFor(failed, 1).OfType<RequestBlocks>()));
        Assert.True(request.Blocks.All(b => b.Piece == 0));
        Assert.Equal(2, request.Blocks.Count);
    }

    [Fact]
    public void DroppedRequestsAreRequestedAgainOnTheNextTick()
    {
        Rig rig = new Rig(new TorrentConfig(MaxRequestsPerPeer: 2)).Downloading();
        rig.Join(1, 0);
        var first = (RequestBlocks)Rig.InputsFor(rig.Notify(1, new UnchokedUs()), 1).Single();

        rig.Notify(1, new RequestsDropped(first.Blocks));
        var again = Assert.IsType<RequestBlocks>(Assert.Single(Rig.InputsFor(rig.Tick(1), 1)));

        Assert.Equal(first.Blocks.ToHashSet(), again.Blocks.ToHashSet());
    }

    [Fact]
    public void AClosedPeersBlocksGoBackToThePool()
    {
        Rig rig = new Rig().Downloading();
        rig.Join(1, 0);
        rig.Join(2, 0);
        var asked = (RequestBlocks)Rig.InputsFor(rig.Notify(1, new UnchokedUs()), 1).Single();

        rig.Notify(1, new Closed("gone"));
        var taken = (RequestBlocks)Rig.InputsFor(rig.Notify(2, new UnchokedUs()), 2).Single();

        Assert.Equal(1, rig.Fsm.PeerCount);
        Assert.Equal(asked.Blocks.ToHashSet(), taken.Blocks.ToHashSet());
    }

    [Fact]
    public void UnsolicitedAndDuplicateBlocksAreIgnored()
    {
        Rig rig = new Rig().Downloading();
        rig.Join(1, AllPieces);
        rig.Notify(1, new UnchokedUs());

        long before = rig.Fsm.Downloaded;
        List<TorrentCommand> commands = rig.Notify(1, new BlockReceived(3, 20000, new byte[100]));   // bad offset

        Assert.Equal(before, rig.Fsm.Downloaded);
        Assert.Empty(commands.OfType<VerifyAndStore>());
    }

    // ---------------------------------------------------------------- seeding

    [Fact]
    public void SeedingServesRequestedBlocksAndSendsOurBitfield()
    {
        var rig = new Rig();
        rig.Do(new StartRequested());
        rig.Do(new HashCheckFinished(PiecesOf(AllPieces)));
        Assert.Equal(TorrentState.Seeding, rig.Fsm.State);

        rig.Do(new PeerJoined(1));
        List<TorrentCommand> handshake = rig.Notify(1, new HandshakeCompleted(new Handshake(0, Torrent.InfoHash, FakePeers.PeerId('R'))));
        Assert.True(Assert.IsType<SendBitfield>(Assert.Single(Rig.InputsFor(handshake, 1))).Pieces.IsComplete);

        List<TorrentCommand> interested = rig.Notify(1, new PeerInterestChanged(true));
        Assert.False(Assert.IsType<SetChoking>(Assert.Single(Rig.InputsFor(interested, 1))).Choking);   // free slot: unchoked at once

        ServeBlockRequest serve = rig.Notify(1, new BlockRequested(2, 16384, 16384)).OfType<ServeBlockRequest>().Single();
        Assert.Equal((1, 2, 16384, 16384), (serve.PeerId, serve.Piece, serve.Begin, serve.Length));
        Assert.Equal(16384, rig.Fsm.Uploaded);
    }

    [Fact]
    public void RequestsForPiecesWeLackAreNotServed()
    {
        Rig rig = new Rig().Downloading(0);
        rig.Join(1, 0);

        Assert.Empty(rig.Notify(1, new BlockRequested(2, 0, 16384)).OfType<ServeBlockRequest>());
        Assert.Single(rig.Notify(1, new BlockRequested(0, 0, 16384)).OfType<ServeBlockRequest>());
    }

    [Fact]
    public void SeedsDisconnectFromEachOther()
    {
        var rig = new Rig();
        rig.Do(new StartRequested());
        rig.Do(new HashCheckFinished(PiecesOf(AllPieces)));
        rig.Do(new PeerJoined(1));
        rig.Notify(1, new HandshakeCompleted(new Handshake(0, Torrent.InfoHash, FakePeers.PeerId('R'))));

        List<TorrentCommand> commands = rig.Notify(1, new BitfieldReceived(PiecesOf(AllPieces)));

        Assert.IsType<Disconnect>(Assert.Single(Rig.InputsFor(commands, 1).OfType<Disconnect>()));
    }

    [Fact]
    public void ChokeRoundsLimitUnchokedPeersToTheSlotsPlusOptimistic()
    {
        var rig = new Rig(new TorrentConfig(UnchokeSlots: 2, ChokeIntervalMs: 1000));
        rig.Do(new StartRequested());
        rig.Do(new HashCheckFinished(PiecesOf(AllPieces)));

        var unchoked = new HashSet<int>();
        for (int peer = 1; peer <= 6; peer++)
        {
            rig.Do(new PeerJoined(peer));
            rig.Notify(peer, new HandshakeCompleted(new Handshake(0, Torrent.InfoHash, FakePeers.PeerId('R'))));
            foreach (SetChoking choke in Rig.InputsFor(rig.Notify(peer, new PeerInterestChanged(true)), peer).OfType<SetChoking>())
            {
                if (!choke.Choking)
                    unchoked.Add(peer);
            }
        }

        Assert.Equal(2, unchoked.Count);                  // the first two interested peers took the free slots

        // A choke round re-decides everyone: at most slots + 1 optimistic peers are unchoked afterwards.
        List<TorrentCommand> round = rig.Tick(1000);
        foreach (SendToPeer command in round.OfType<SendToPeer>())
        {
            if (command.Input is SetChoking choke)
            {
                if (choke.Choking)
                    unchoked.Remove(command.PeerId);
                else
                    unchoked.Add(command.PeerId);
            }
        }

        Assert.InRange(unchoked.Count, 1, 3);
    }
}

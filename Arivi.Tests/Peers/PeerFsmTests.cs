using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Akka.TestKit;
using Arivi.MetaInfo;
using Arivi.Peers;
using Arivi.Tests.Support;
using Arivi.Wire;
using Xunit;
using Xunit.Abstractions;

namespace Arivi.Tests.Peers;

public class PeerFsmTests(ITestOutputHelper output) : ArivaTestKit(output)
{
    private static readonly byte[] OurId = FakePeers.PeerId('O');

    // 4 pieces of 32 KiB: two blocks each.
    private static readonly Torrent Torrent = TestTorrents.Single(TestTorrents.Content(4 * 32768), 32768);

    private sealed record Rig(TestFSMRef<PeerFsm, PeerPhase, PeerData> Fsm, RecordingWire Wire)
    {
        public void Tell(object message) => Fsm.Tell(message);

        public void Receive(WireMessage message) => Fsm.Tell(new MessageReceived(message));

        public PeerPhase Phase => Fsm.StateName;
        public PeerData Data => Fsm.StateData;
    }

    private Rig Make(bool initiator = true, PeerTimeouts timeouts = null)
    {
        var wire = new RecordingWire();
        IActorRef owner = TestActor;
        PeerTimeouts effective = timeouts ?? new PeerTimeouts();
        Func<TimeSpan> clock = Clock.Read;
        Func<IActorRef, IPeerWire> wireFactory = _ => wire;

        Props props = Props.Create(() => new PeerFsm(1, owner, Torrent, OurId, initiator, effective, clock, wireFactory));
        return new Rig(new TestFSMRef<PeerFsm, PeerPhase, PeerData>(Sys, props), wire);
    }

    // Connects and handshakes successfully, consuming the HandshakeCompleted notification.
    private Rig Active(bool initiator = true, bool unchoked = false, PeerTimeouts timeouts = null)
    {
        Rig rig = Make(initiator, timeouts);
        rig.Tell(new SocketConnected());
        rig.Tell(new HandshakeReceived(RemoteHandshake()));
        Notification<HandshakeCompleted>();

        if (unchoked)
        {
            rig.Receive(WireMessage.Unchoke);
            Notification<UnchokedUs>();
        }

        return rig;
    }

    private static Handshake RemoteHandshake(InfoHash? infoHash = null, byte[] peerId = null) =>
        new(0, infoHash ?? Torrent.InfoHash, peerId ?? FakePeers.PeerId('R'));

    private static Bitfield PiecesOf(params int[] pieces)
    {
        var bitfield = new Bitfield(Torrent.PieceCount);
        foreach (int piece in pieces)
            bitfield.Set(piece);
        return bitfield;
    }

    private T Notification<T>() where T : PeerNotification => Assert.IsType<T>(ExpectMsg<PeerNotified>().Notification);

    private void ExpectClosed(Rig rig, string reasonContains)
    {
        var closed = Notification<Closed>();
        Assert.Contains(reasonContains, closed.Reason);
        Assert.True(rig.Wire.Closed);

        Watch(rig.Fsm);
        ExpectTerminated(rig.Fsm);
    }

    // ---------------------------------------------------------------- handshake

    [Fact]
    public void StartsTheTransportWhenItStarts()
    {
        Rig rig = Make();

        Assert.True(rig.Wire.Started);
        Assert.Equal(PeerPhase.Connecting, rig.Phase);
    }

    [Fact]
    public void InitiatorSpeaksFirstAndBecomesActiveOnAValidReply()
    {
        Rig rig = Make(initiator: true);

        rig.Tell(new SocketConnected());
        Assert.Equal(PeerPhase.Handshaking, rig.Phase);
        Assert.Single(rig.Wire.Handshakes);
        Assert.True(rig.Wire.Handshakes[0].InfoHash == Torrent.InfoHash);

        rig.Tell(new HandshakeReceived(RemoteHandshake()));

        Assert.Equal(PeerPhase.Active, rig.Phase);
        Notification<HandshakeCompleted>();
        Assert.Single(rig.Wire.Handshakes);                // ours was sent once, already
        Assert.Equal(1, rig.Wire.Acknowledged);            // the handshake was taken off the connection's window
    }

    [Fact]
    public void ListenerWaitsForTheRemoteHandshakeThenAnswers()
    {
        Rig rig = Make(initiator: false);

        rig.Tell(new SocketConnected());
        Assert.Empty(rig.Wire.Handshakes);

        rig.Tell(new HandshakeReceived(RemoteHandshake()));

        Assert.Equal(PeerPhase.Active, rig.Phase);
        Assert.Single(rig.Wire.Handshakes);
    }

    [Fact]
    public void RejectsAPeerOnADifferentTorrent()
    {
        Torrent other = TestTorrents.Single(TestTorrents.Content(5000, seed: 99), 1024);
        Rig rig = Make();
        rig.Tell(new SocketConnected());

        rig.Tell(new HandshakeReceived(RemoteHandshake(other.InfoHash)));

        ExpectClosed(rig, "different torrent");
    }

    [Fact]
    public void RejectsAConnectionToOurselves()
    {
        Rig rig = Make();
        rig.Tell(new SocketConnected());

        rig.Tell(new HandshakeReceived(RemoteHandshake(peerId: OurId)));

        ExpectClosed(rig, "ourselves");
    }

    [Fact]
    public void HandshakeTimeoutClosesTheConnection()
    {
        Rig rig = Make(timeouts: new PeerTimeouts(HandshakeMs: 1000));
        rig.Tell(new SocketConnected());

        Advance(999);
        Assert.Equal(PeerPhase.Handshaking, rig.Phase);
        NoMessage();

        Advance(1);
        ExpectClosed(rig, "timed out");
    }

    [Fact]
    public void MessagesBeforeTheHandshakeAreAProtocolViolation()
    {
        Rig rig = Make();
        rig.Tell(new SocketConnected());

        rig.Receive(WireMessage.Unchoke);

        ExpectClosed(rig, "before the handshake");
    }

    // ---------------------------------------------------------------- messages from the peer

    [Fact]
    public void TracksChokeAndInterestFlagsAsData()
    {
        Rig rig = Active();
        Assert.True(rig.Data.PeerChoking);
        Assert.False(rig.Data.PeerInterested);

        rig.Receive(WireMessage.Unchoke);
        Notification<UnchokedUs>();
        Assert.False(rig.Data.PeerChoking);

        rig.Receive(WireMessage.Interested);
        Assert.True(Notification<PeerInterestChanged>().Interested);
        Assert.True(rig.Data.PeerInterested);

        rig.Receive(WireMessage.NotInterested);
        Assert.False(Notification<PeerInterestChanged>().Interested);
        Assert.False(rig.Data.PeerInterested);
    }

    [Fact]
    public void EveryReceivedMessageIsAcknowledgedSoTheConnectionKeepsReading()
    {
        Rig rig = Active();
        int before = rig.Wire.Acknowledged;

        rig.Receive(WireMessage.KeepAlive);
        rig.Receive(WireMessage.Port(6881));
        rig.Receive(WireMessage.Have(1));
        Notification<HaveReceived>();

        Assert.Equal(before + 3, rig.Wire.Acknowledged);
    }

    [Fact]
    public void AValidBitfieldMustComeFirst()
    {
        Rig rig = Active();

        rig.Receive(WireMessage.Bitfield(PiecesOf(1, 3).ToWire()));

        Bitfield received = Notification<BitfieldReceived>().Pieces;
        Assert.True(received.Get(1) && received.Get(3) && !received.Get(0));
        Assert.True(rig.Fsm.UnderlyingActor.PeerPieces.Get(3));
    }

    [Fact]
    public void ALateOrMalformedBitfieldIsRejected()
    {
        Rig late = Active();
        late.Receive(WireMessage.Unchoke);
        Notification<UnchokedUs>();
        late.Receive(WireMessage.Bitfield(PiecesOf(1).ToWire()));
        ExpectClosed(late, "Bitfield");

        Rig wrongLength = Active();
        wrongLength.Receive(WireMessage.Bitfield(new byte[5]));
        ExpectClosed(wrongLength, "Bitfield");

        Rig spareBits = Active();
        spareBits.Receive(WireMessage.Bitfield(new byte[] { 0b1111_1111 }));     // 4 pieces: the low 4 bits must be zero
        ExpectClosed(spareBits, "Bitfield");
    }

    [Fact]
    public void HaveIsRangeCheckedAndNotRepeated()
    {
        Rig rig = Active();

        rig.Receive(WireMessage.Have(2));
        Assert.Equal(2, Notification<HaveReceived>().Piece);

        rig.Receive(WireMessage.Have(2));                    // duplicate: no second notification
        NoMessage();

        rig.Receive(WireMessage.Have(4));                    // only 0..3 exist
        ExpectClosed(rig, "does not exist");
    }

    [Fact]
    public void OnlyBlocksWeAskedForAreAccepted()
    {
        Rig rig = Active(unchoked: true);
        rig.Tell(new RequestBlocks([new BlockRequest(1, 0, 16384)]));

        rig.Receive(WireMessage.Piece(2, 0, new byte[16384]));        // never requested
        rig.Receive(WireMessage.Piece(1, 0, new byte[100]));          // wrong length
        NoMessage();

        rig.Receive(WireMessage.Piece(1, 0, new byte[16384]));
        var block = Notification<BlockReceived>();
        Assert.Equal((1, 0), (block.Piece, block.Begin));
        Assert.Equal(0, rig.Fsm.UnderlyingActor.OutstandingRequests);

        rig.Receive(WireMessage.Piece(1, 0, new byte[16384]));        // a second copy is dropped
        NoMessage();
    }

    [Fact]
    public void RequestsFromThePeerAreServedOnlyWhileWeAreNotChokingIt()
    {
        Rig rig = Active();

        rig.Receive(WireMessage.Request(0, 0, 16384));                // we start out choking
        NoMessage();

        rig.Tell(new SetChoking(false));
        rig.Receive(WireMessage.Request(0, 16384, 16384));
        Assert.Equal(16384, Notification<BlockRequested>().Begin);
    }

    [Theory]
    [InlineData(9, 0, 16384)]          // no such piece
    [InlineData(0, 0, 1_000_000)]      // absurd length
    [InlineData(0, 30000, 16384)]      // runs past the end of the piece
    [InlineData(0, 0, 0)]              // empty request
    public void InvalidRequestsAreAProtocolViolation(int piece, int begin, int length)
    {
        Rig rig = Active();
        rig.Tell(new SetChoking(false));

        rig.Receive(WireMessage.Request(piece, begin, length));

        ExpectClosed(rig, "Invalid block request");
    }

    // ---------------------------------------------------------------- commands

    [Fact]
    public void ChokingUsDropsOutstandingRequests()
    {
        Rig rig = Active(unchoked: true);
        BlockRequest[] blocks = [new(0, 0, 16384), new(0, 16384, 16384)];
        rig.Tell(new RequestBlocks(blocks));
        Assert.Equal(2, rig.Fsm.UnderlyingActor.OutstandingRequests);

        rig.Receive(WireMessage.Choke);

        var dropped = Notification<RequestsDropped>();
        Assert.Equal(blocks.ToHashSet(), dropped.Blocks.ToHashSet());
        Notification<ChokedUs>();
        Assert.Equal(0, rig.Fsm.UnderlyingActor.OutstandingRequests);
        Assert.True(rig.Data.PeerChoking);
    }

    [Fact]
    public void RequestsWhileChokedAreHandedStraightBack()
    {
        Rig rig = Active();
        BlockRequest[] blocks = [new(0, 0, 16384)];

        rig.Tell(new RequestBlocks(blocks));

        Assert.Equal(blocks, Notification<RequestsDropped>().Blocks);
        Assert.Empty(rig.Wire.Messages);
    }

    [Fact]
    public void SendsRequestsAndOnlyChangesFlagsWhenTheyActuallyChange()
    {
        Rig rig = Active(unchoked: true);

        rig.Tell(new RequestBlocks([new BlockRequest(3, 16384, 16384)]));
        WireMessage request = Assert.Single(rig.Wire.Messages);
        Assert.Equal((MessageKind.Request, 3, 16384, 16384), (request.Kind, request.Index, request.Begin, request.Length));

        rig.Tell(new SetInterested(true));
        rig.Tell(new SetInterested(true));                     // already interested: nothing more is sent
        rig.Tell(new SetChoking(false));
        rig.Tell(new SetChoking(false));
        rig.Tell(new AnnounceHave(1));
        rig.Tell(new SendBitfield(PiecesOf(0)));

        Assert.Equal(
            [MessageKind.Request, MessageKind.Interested, MessageKind.Unchoke, MessageKind.Have, MessageKind.Bitfield],
            rig.Wire.Messages.Select(m => m.Kind).ToArray());
        Assert.True(rig.Data.AmInterested);
        Assert.False(rig.Data.AmChoking);
    }

    [Fact]
    public void ServesBlocksOnlyWhenUnchoked()
    {
        Rig rig = Active();
        byte[] data = new byte[16384];

        rig.Tell(new ServeBlock(0, 0, data));
        Assert.Empty(rig.Wire.Messages);

        rig.Tell(new SetChoking(false));
        rig.Tell(new ServeBlock(0, 0, data));
        WireMessage piece = rig.Wire.Messages.Single(m => m.Kind == MessageKind.Piece);
        Assert.Equal(16384, piece.Payload.Length);
    }

    [Fact]
    public void RefusedSendsDropTheSlowPeer()
    {
        Rig rig = Active();
        rig.Wire.RefuseSends = true;

        rig.Tell(new SetInterested(true));

        ExpectClosed(rig, "Outbox is full");
    }

    // ---------------------------------------------------------------- timers (virtual time)

    [Fact]
    public void UnansweredRequestsTimeOutAndAreGivenBack()
    {
        Rig rig = Active(unchoked: true, timeouts: new PeerTimeouts(RequestMs: 5000, InactivityMs: 1_000_000, KeepAliveMs: 1_000_000));
        BlockRequest block = new(0, 0, 16384);
        rig.Tell(new RequestBlocks([block]));

        Advance(4000);
        NoMessage();

        Advance(1000);
        Assert.Equal(new[] { block }, Notification<RequestsDropped>().Blocks);
        Assert.Equal(0, rig.Fsm.UnderlyingActor.OutstandingRequests);

        Advance(10_000);                                       // not reported twice
        NoMessage();
    }

    [Fact]
    public void KeepAlivesAreSentAndSilentPeersAreDropped()
    {
        Rig rig = Active(timeouts: new PeerTimeouts(InactivityMs: 10_000, KeepAliveMs: 3000));

        Advance(3000);
        Assert.Equal(1, rig.Wire.Messages.Count(m => m.Kind == MessageKind.KeepAlive));

        Advance(1000);                                         // just sent one
        Assert.Equal(1, rig.Wire.Messages.Count(m => m.Kind == MessageKind.KeepAlive));

        rig.Receive(WireMessage.KeepAlive);                    // proof of life at t=4s
        Advance(6000);                                         // t=10s: only 6s of silence
        Assert.Equal(PeerPhase.Active, rig.Phase);

        Advance(4000);                                         // t=14s: 10s of silence
        ExpectClosed(rig, "silent");
    }

    // ---------------------------------------------------------------- ending

    [Fact]
    public void ARemoteCloseEndsTheActorAndReportsTheReasonOnce()
    {
        Rig rig = Active();

        rig.Tell(new ConnectionClosed("remote closed"));

        ExpectClosed(rig, "remote closed");
        NoMessage();
    }

    [Fact]
    public void DisconnectCommandClosesWithItsReason()
    {
        Rig rig = Active();

        rig.Tell(new Disconnect("done with you"));

        ExpectClosed(rig, "done with you");
    }

    [Fact]
    public void ClosingBeforeTheHandshakeStillClosesAndReports()
    {
        Rig rig = Make();

        rig.Tell(new ConnectionClosed("never connected"));

        ExpectClosed(rig, "never connected");
    }
}

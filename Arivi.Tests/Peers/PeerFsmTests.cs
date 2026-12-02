using System;
using System.Collections.Generic;
using System.Linq;
using Arivi.MetaInfo;
using Arivi.Peers;
using Arivi.Tests.Support;
using Arivi.Wire;
using Xunit;

namespace Arivi.Tests.Peers;

public class PeerFsmTests
{
    private static readonly byte[] OurId = FakePeers.PeerId('O');

    // 4 pieces of 32 KiB: two blocks each.
    private static readonly Torrent Torrent = TestTorrents.Single(TestTorrents.Content(4 * 32768), 32768);

    private sealed class Rig
    {
        private long _now;

        public Rig(bool initiator = true, PeerTimeouts timeouts = null)
        {
            Fsm = new PeerFsm(Torrent, OurId, initiator, timeouts ?? new PeerTimeouts(), 0);
        }

        public PeerFsm Fsm { get; }

        public List<PeerOutput> Step(PeerInput input, long advanceMs = 0)
        {
            _now += advanceMs;
            var outputs = new List<PeerOutput>();
            Fsm.Handle(input, _now, outputs);
            return outputs;
        }

        public List<PeerOutput> Tick(long advanceMs)
        {
            _now += advanceMs;
            var outputs = new List<PeerOutput>();
            Fsm.Tick(_now, outputs);
            return outputs;
        }

        public List<PeerOutput> Receive(WireMessage message) => Step(new MessageReceived(message));

        // Connect and handshake successfully.
        public Rig Active(bool unchoked = false)
        {
            Step(new SocketConnected());
            Step(new HandshakeReceived(RemoteHandshake()));
            if (unchoked)
                Receive(WireMessage.Unchoke);
            return this;
        }
    }

    private static Handshake RemoteHandshake(InfoHash? infoHash = null, byte[] peerId = null) =>
        new(0, infoHash ?? Torrent.InfoHash, peerId ?? FakePeers.PeerId('R'));

    private static IEnumerable<PeerNotification> Notifications(IEnumerable<PeerOutput> outputs) =>
        outputs.OfType<Notify>().Select(n => n.Notification);

    private static IEnumerable<WireMessage> Messages(IEnumerable<PeerOutput> outputs) =>
        outputs.OfType<SendMessage>().Select(m => m.Message);

    private static Bitfield PiecesOf(params int[] pieces)
    {
        var bitfield = new Bitfield(Torrent.PieceCount);
        foreach (int piece in pieces)
            bitfield.Set(piece);
        return bitfield;
    }

    // ---------------------------------------------------------------- handshake

    [Fact]
    public void InitiatorSpeaksFirstAndBecomesActiveOnAValidReply()
    {
        var rig = new Rig(initiator: true);

        Assert.Equal(PeerPhase.Connecting, rig.Fsm.Phase);
        Assert.IsType<SendHandshake>(Assert.Single(rig.Step(new SocketConnected())));
        Assert.Equal(PeerPhase.Handshaking, rig.Fsm.Phase);

        List<PeerOutput> outputs = rig.Step(new HandshakeReceived(RemoteHandshake()));

        Assert.Equal(PeerPhase.Active, rig.Fsm.Phase);
        Assert.IsType<HandshakeCompleted>(Assert.Single(Notifications(outputs)));
        Assert.DoesNotContain(outputs, o => o is SendHandshake);
    }

    [Fact]
    public void ListenerWaitsForTheRemoteHandshakeThenAnswers()
    {
        var rig = new Rig(initiator: false);

        Assert.Empty(rig.Step(new SocketConnected()));
        List<PeerOutput> outputs = rig.Step(new HandshakeReceived(RemoteHandshake()));

        Assert.Equal(PeerPhase.Active, rig.Fsm.Phase);
        Assert.Contains(outputs, o => o is SendHandshake);
    }

    [Fact]
    public void RejectsAPeerOnADifferentTorrentOrOurselves()
    {
        Torrent other = TestTorrents.Single(TestTorrents.Content(5000, seed: 99), 1024);

        var wrongTorrent = new Rig();
        wrongTorrent.Step(new SocketConnected());
        List<PeerOutput> outputs = wrongTorrent.Step(new HandshakeReceived(RemoteHandshake(other.InfoHash)));
        Assert.Equal(PeerPhase.Closed, wrongTorrent.Fsm.Phase);
        Assert.Contains(outputs, o => o is Close);
        Assert.Contains(Notifications(outputs), n => n is Closed);

        var self = new Rig();
        self.Step(new SocketConnected());
        self.Step(new HandshakeReceived(RemoteHandshake(peerId: OurId)));
        Assert.Equal(PeerPhase.Closed, self.Fsm.Phase);
    }

    [Fact]
    public void HandshakeTimeoutClosesTheConnection()
    {
        var rig = new Rig(timeouts: new PeerTimeouts(HandshakeMs: 1000));
        rig.Step(new SocketConnected());

        Assert.Empty(rig.Tick(999));
        Assert.Contains(rig.Tick(1), o => o is Close);
        Assert.Equal(PeerPhase.Closed, rig.Fsm.Phase);
    }

    [Fact]
    public void MessagesBeforeTheHandshakeAreAProtocolViolation()
    {
        var rig = new Rig();
        rig.Step(new SocketConnected());

        Assert.Contains(rig.Receive(WireMessage.Unchoke), o => o is Close);
    }

    // ---------------------------------------------------------------- messages from the peer

    [Fact]
    public void TracksChokeAndInterestFlagsAsData()
    {
        Rig rig = new Rig().Active();

        Assert.True(rig.Fsm.PeerChoking);
        Assert.IsType<UnchokedUs>(Assert.Single(Notifications(rig.Receive(WireMessage.Unchoke))));
        Assert.False(rig.Fsm.PeerChoking);

        Assert.Equal(true, ((PeerInterestChanged)Assert.Single(Notifications(rig.Receive(WireMessage.Interested)))).Interested);
        Assert.True(rig.Fsm.PeerInterested);
        rig.Receive(WireMessage.NotInterested);
        Assert.False(rig.Fsm.PeerInterested);
    }

    [Fact]
    public void BitfieldMustComeFirstAndBeValid()
    {
        Rig good = new Rig().Active();
        var received = (BitfieldReceived)Assert.Single(Notifications(good.Receive(WireMessage.Bitfield(PiecesOf(1, 3).ToWire()))));
        Assert.True(received.Pieces.Get(1) && received.Pieces.Get(3));

        Rig late = new Rig().Active();
        late.Receive(WireMessage.Unchoke);
        Assert.Contains(late.Receive(WireMessage.Bitfield(PiecesOf(1).ToWire())), o => o is Close);

        Rig badLength = new Rig().Active();
        Assert.Contains(badLength.Receive(WireMessage.Bitfield(new byte[5])), o => o is Close);

        Rig spareBits = new Rig().Active();
        Assert.Contains(spareBits.Receive(WireMessage.Bitfield(new byte[] { 0b1111_1111 })), o => o is Close);   // 4 pieces: low 4 bits must be 0
    }

    [Fact]
    public void HaveIsRangeCheckedAndNotRepeated()
    {
        Rig rig = new Rig().Active();

        Assert.Equal(2, ((HaveReceived)Assert.Single(Notifications(rig.Receive(WireMessage.Have(2))))).Piece);
        Assert.Empty(rig.Receive(WireMessage.Have(2)));                      // duplicate
        Assert.True(rig.Fsm.PeerPieces.Get(2));

        Assert.Contains(rig.Receive(WireMessage.Have(4)), o => o is Close);   // only 0..3 exist
    }

    [Fact]
    public void OnlyBlocksWeAskedForAreAccepted()
    {
        Rig rig = new Rig().Active(unchoked: true);
        rig.Step(new RequestBlocks([new BlockRequest(1, 0, 16384)]));

        Assert.Empty(rig.Receive(WireMessage.Piece(2, 0, new byte[16384])));          // never requested
        Assert.Empty(rig.Receive(WireMessage.Piece(1, 0, new byte[100])));            // wrong length

        var block = (BlockReceived)Assert.Single(Notifications(rig.Receive(WireMessage.Piece(1, 0, new byte[16384]))));
        Assert.Equal(1, block.Piece);
        Assert.Equal(0, rig.Fsm.OutstandingRequests);
        Assert.Empty(rig.Receive(WireMessage.Piece(1, 0, new byte[16384])));          // a second copy is dropped
    }

    [Fact]
    public void RequestsFromThePeerAreServedOnlyWhileWeAreNotChokingIt()
    {
        Rig rig = new Rig().Active();

        Assert.Empty(rig.Receive(WireMessage.Request(0, 0, 16384)));                  // we start out choking
        rig.Step(new SetChoking(false));
        var request = (BlockRequested)Assert.Single(Notifications(rig.Receive(WireMessage.Request(0, 16384, 16384))));
        Assert.Equal(16384, request.Begin);

        Assert.Contains(rig.Receive(WireMessage.Request(9, 0, 16384)), o => o is Close);        // no such piece
        Assert.True(rig.Fsm.Phase == PeerPhase.Closed);

        Rig huge = new Rig().Active();
        Assert.Contains(huge.Receive(WireMessage.Request(0, 0, 1_000_000)), o => o is Close);   // absurd length
        Rig beyond = new Rig().Active();
        Assert.Contains(beyond.Receive(WireMessage.Request(0, 30000, 16384)), o => o is Close); // runs past the piece
    }

    // ---------------------------------------------------------------- commands and timers

    [Fact]
    public void ChokingUsDropsOutstandingRequests()
    {
        Rig rig = new Rig().Active(unchoked: true);
        BlockRequest[] blocks = [new(0, 0, 16384), new(0, 16384, 16384)];
        rig.Step(new RequestBlocks(blocks));
        Assert.Equal(2, rig.Fsm.OutstandingRequests);

        List<Notify> notifications = rig.Receive(WireMessage.Choke).OfType<Notify>().ToList();

        var dropped = Assert.IsType<RequestsDropped>(notifications[0].Notification);
        Assert.Equal(blocks.ToHashSet(), dropped.Blocks.ToHashSet());
        Assert.IsType<ChokedUs>(notifications[1].Notification);
        Assert.Equal(0, rig.Fsm.OutstandingRequests);
    }

    [Fact]
    public void RequestsWhileChokedAreHandedStraightBack()
    {
        Rig rig = new Rig().Active();
        BlockRequest[] blocks = [new(0, 0, 16384)];

        List<PeerOutput> outputs = rig.Step(new RequestBlocks(blocks));

        Assert.Empty(Messages(outputs));
        Assert.Equal(blocks, ((RequestsDropped)Assert.Single(Notifications(outputs))).Blocks);
    }

    [Fact]
    public void SendsRequestsAndOnlyChangesFlagsWhenTheyActuallyChange()
    {
        Rig rig = new Rig().Active(unchoked: true);

        WireMessage request = Assert.Single(Messages(rig.Step(new RequestBlocks([new BlockRequest(3, 16384, 16384)]))));
        Assert.Equal((MessageKind.Request, 3, 16384, 16384), (request.Kind, request.Index, request.Begin, request.Length));

        Assert.Equal(MessageKind.Interested, Assert.Single(Messages(rig.Step(new SetInterested(true)))).Kind);
        Assert.Empty(rig.Step(new SetInterested(true)));                       // already interested
        Assert.Equal(MessageKind.Unchoke, Assert.Single(Messages(rig.Step(new SetChoking(false)))).Kind);
        Assert.Empty(rig.Step(new SetChoking(false)));
        Assert.Equal(MessageKind.Have, Assert.Single(Messages(rig.Step(new AnnounceHave(1)))).Kind);
        Assert.Equal(MessageKind.Bitfield, Assert.Single(Messages(rig.Step(new SendBitfield(PiecesOf(0))))).Kind);
    }

    [Fact]
    public void ServesBlocksOnlyWhenUnchoked()
    {
        Rig rig = new Rig().Active();
        byte[] data = new byte[16384];

        Assert.Empty(rig.Step(new ServeBlock(0, 0, data)));
        rig.Step(new SetChoking(false));
        WireMessage piece = Assert.Single(Messages(rig.Step(new ServeBlock(0, 0, data))));
        Assert.Equal(MessageKind.Piece, piece.Kind);
        Assert.Equal(16384, piece.Payload.Length);
    }

    [Fact]
    public void UnansweredRequestsTimeOutAndAreGivenBack()
    {
        Rig rig = new Rig(timeouts: new PeerTimeouts(RequestMs: 5000, InactivityMs: 1_000_000, KeepAliveMs: 1_000_000)).Active(unchoked: true);
        BlockRequest block = new(0, 0, 16384);
        rig.Step(new RequestBlocks([block]));

        Assert.Empty(rig.Tick(4999));
        var dropped = (RequestsDropped)Assert.Single(Notifications(rig.Tick(1)));
        Assert.Equal(new[] { block }, dropped.Blocks);
        Assert.Equal(0, rig.Fsm.OutstandingRequests);
        Assert.Empty(rig.Tick(10_000));                                         // not reported twice
    }

    [Fact]
    public void KeepAlivesAreSentAndSilentPeersAreDropped()
    {
        Rig rig = new Rig(timeouts: new PeerTimeouts(InactivityMs: 10_000, KeepAliveMs: 3000)).Active();

        Assert.Equal(MessageKind.KeepAlive, Assert.Single(Messages(rig.Tick(3000))).Kind);
        Assert.Empty(rig.Tick(1000));                                           // just sent one

        rig.Receive(WireMessage.KeepAlive);                                     // proof of life resets the inactivity clock
        Assert.DoesNotContain(rig.Tick(6000), o => o is Close);
        Assert.Contains(rig.Tick(10_000), o => o is Close);
        Assert.Equal(PeerPhase.Closed, rig.Fsm.Phase);
    }

    [Fact]
    public void ClosedIsTerminal()
    {
        Rig rig = new Rig().Active();
        var closed = (Closed)Assert.Single(Notifications(rig.Step(new ConnectionClosed("gone"))));
        Assert.Equal("gone", closed.Reason);

        Assert.Empty(rig.Step(new SetInterested(true)));
        Assert.Empty(rig.Receive(WireMessage.Unchoke));
        Assert.Empty(rig.Tick(1_000_000));
        Assert.Equal(PeerPhase.Closed, rig.Fsm.Phase);
    }

    [Fact]
    public void DisconnectCommandClosesWithItsReason()
    {
        Rig rig = new Rig().Active();

        List<PeerOutput> outputs = rig.Step(new Disconnect("done with you"));

        Assert.Equal("done with you", Assert.Single(outputs.OfType<Close>()).Reason);
        Assert.Equal(PeerPhase.Closed, rig.Fsm.Phase);
    }
}

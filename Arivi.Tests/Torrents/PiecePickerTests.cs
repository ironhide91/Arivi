using System;
using System.Collections.Generic;
using System.Linq;
using Arivi.MetaInfo;
using Arivi.Tests.Support;
using Arivi.Torrents;
using Arivi.Wire;
using Xunit;

namespace Arivi.Tests.Torrents;

public class PiecePickerTests
{
    private const int PieceLength = 32 * 1024;   // two blocks per piece

    // 5 pieces; the last one is 4 bytes + ... : 4 * 32768 + 20000 bytes -> last piece has 2 blocks (16384 + 3616).
    private static Torrent MakeTorrent() => TestTorrents.Single(TestTorrents.Content(4 * PieceLength + 20_000), PieceLength);

    private static PiecePicker MakePicker(Torrent torrent, int maxActive = 32) => new(torrent, new Random(1), maxActive);

    private static Bitfield Pieces(Torrent torrent, params int[] have)
    {
        var bitfield = new Bitfield(torrent.PieceCount);
        foreach (int piece in have)
            bitfield.Set(piece);
        return bitfield;
    }

    private static List<BlockRequest> Pick(PiecePicker picker, int peer, int max)
    {
        var blocks = new List<BlockRequest>();
        picker.PickBlocks(peer, max, blocks);
        return blocks;
    }

    [Fact]
    public void PicksTheRarestPieceFirst()
    {
        Torrent torrent = MakeTorrent();
        PiecePicker picker = MakePicker(torrent);

        picker.SetPeerPieces(1, Pieces(torrent, 0, 1, 2, 3, 4));
        picker.SetPeerPieces(2, Pieces(torrent, 0, 1, 2, 3));    // piece 4 only on peer 1
        picker.SetPeerPieces(3, Pieces(torrent, 0, 1, 2, 3));

        List<BlockRequest> blocks = Pick(picker, 1, 2);

        Assert.Equal(2, blocks.Count);
        Assert.True(blocks.All(b => b.Piece == 4));
    }

    [Fact]
    public void FinishesStartedPiecesBeforeOpeningNewOnes()
    {
        Torrent torrent = MakeTorrent();
        PiecePicker picker = MakePicker(torrent);
        picker.SetPeerPieces(1, Pieces(torrent, 0, 1, 2, 3, 4));

        BlockRequest first = Pick(picker, 1, 1).Single();
        List<BlockRequest> next = Pick(picker, 1, 1);

        Assert.Equal(first.Piece, next.Single().Piece);
        Assert.NotEqual(first.Begin, next.Single().Begin);
        Assert.Equal(1, picker.ActivePieces);
    }

    [Fact]
    public void OnlyRequestsPiecesThePeerHasAndNeverTwiceUntilReleased()
    {
        Torrent torrent = MakeTorrent();
        PiecePicker picker = MakePicker(torrent);
        picker.SetPeerPieces(1, Pieces(torrent, 2));

        List<BlockRequest> all = Pick(picker, 1, 100);

        Assert.Equal(2, all.Count);
        Assert.True(all.All(b => b.Piece == 2));
        Assert.Empty(Pick(picker, 1, 100));                        // everything is already requested
    }

    [Fact]
    public void LastBlockOfTheLastPieceIsShort()
    {
        Torrent torrent = MakeTorrent();
        PiecePicker picker = MakePicker(torrent);
        picker.SetPeerPieces(1, Pieces(torrent, 4));

        List<BlockRequest> blocks = Pick(picker, 1, 10);

        Assert.Equal(new[] { 16384, 3616 }, blocks.Select(b => b.Length).ToArray());
        Assert.Equal(new[] { 0, 16384 }, blocks.Select(b => b.Begin).ToArray());
    }

    [Fact]
    public void CapsHowManyPiecesAreInFlight()
    {
        Torrent torrent = MakeTorrent();
        PiecePicker picker = MakePicker(torrent, maxActive: 2);
        picker.SetPeerPieces(1, Pieces(torrent, 0, 1, 2, 3, 4));

        List<BlockRequest> blocks = Pick(picker, 1, 100);

        Assert.Equal(2, picker.ActivePieces);
        Assert.Equal(4, blocks.Count);
    }

    [Fact]
    public void ReleasedAndAbandonedBlocksCanBeRequestedAgain()
    {
        Torrent torrent = MakeTorrent();
        PiecePicker picker = MakePicker(torrent);
        picker.SetPeerPieces(1, Pieces(torrent, 0));
        picker.SetPeerPieces(2, Pieces(torrent, 0));

        List<BlockRequest> blocks = Pick(picker, 1, 2);
        picker.ReleaseBlock(blocks[0].Piece, blocks[0].Begin);
        Assert.Equal(blocks[0], Pick(picker, 2, 5).Single());      // timed-out block goes to another peer

        picker.RemovePeer(1);                                      // peer 1's other block is released too
        Assert.Equal(blocks[1], Pick(picker, 2, 5).Single());
    }

    [Fact]
    public void ClassifiesIncomingBlocks()
    {
        Torrent torrent = MakeTorrent();
        PiecePicker picker = MakePicker(torrent);
        picker.SetPeerPieces(1, Pieces(torrent, 0));
        Pick(picker, 1, 2);

        Assert.Equal(BlockOutcome.Unexpected, picker.OnBlockReceived(3, 0, 16384));       // piece not started
        Assert.Equal(BlockOutcome.Unexpected, picker.OnBlockReceived(0, 100, 16384));     // not block aligned
        Assert.Equal(BlockOutcome.Unexpected, picker.OnBlockReceived(0, 0, 1000));        // wrong size
        Assert.Equal(BlockOutcome.Accepted, picker.OnBlockReceived(0, 0, 16384));
        Assert.Equal(BlockOutcome.Duplicate, picker.OnBlockReceived(0, 0, 16384));
        Assert.Equal(BlockOutcome.PieceComplete, picker.OnBlockReceived(0, 16384, 16384));
    }

    [Fact]
    public void FailedPiecesStartOverAndVerifiedPiecesAreHave()
    {
        Torrent torrent = MakeTorrent();
        PiecePicker picker = MakePicker(torrent);
        picker.SetPeerPieces(1, Pieces(torrent, 0));           // only piece 0 is on offer, so the choice is deterministic

        Pick(picker, 1, 2);
        picker.OnBlockReceived(0, 0, 16384);
        Assert.Equal(BlockOutcome.PieceComplete, picker.OnBlockReceived(0, 16384, 16384));

        picker.OnPieceVerified(0, ok: false);
        Assert.False(picker.Have.Get(0));
        Assert.Equal(0, picker.ActivePieces);

        List<BlockRequest> again = Pick(picker, 1, 5);          // the whole piece is requestable again from scratch
        Assert.Equal(2, again.Count);
        Assert.True(again.All(b => b.Piece == 0));

        picker.OnBlockReceived(0, 0, 16384);
        picker.OnBlockReceived(0, 16384, 16384);
        picker.OnPieceVerified(0, ok: true);

        Assert.True(picker.Have.Get(0));
        Assert.Equal(0, picker.ActivePieces);
        Assert.False(picker.IsInterestedIn(1));                 // peer 1 has nothing we still need
        Assert.Empty(Pick(picker, 1, 5));
    }

    [Fact]
    public void TracksInterestAndAvailability()
    {
        Torrent torrent = MakeTorrent();
        PiecePicker picker = MakePicker(torrent);

        Assert.False(picker.IsInterestedIn(1));                   // unknown peer
        picker.SetPeerPieces(1, Pieces(torrent, 0, 1));
        picker.PeerHas(1, 2);
        picker.PeerHas(1, 2);                                     // repeated Have must not double count
        picker.PeerHas(2, 2);

        Assert.True(picker.IsInterestedIn(1));
        Assert.Equal(2, picker.Availability(2));
        Assert.False(picker.PeerIsSeed(1));

        picker.MarkHave(0);
        picker.MarkHave(1);
        picker.MarkHave(2);
        Assert.False(picker.IsInterestedIn(1));                   // nothing left to want from peer 1

        picker.RemovePeer(1);
        Assert.Equal(1, picker.Availability(2));
    }
}

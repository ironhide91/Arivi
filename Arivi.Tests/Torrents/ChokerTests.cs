using System;
using System.Collections.Generic;
using System.Linq;
using Arivi.Torrents;
using Xunit;

namespace Arivi.Tests.Torrents;

public class ChokerTests
{
    private static List<ChokeCandidate> Peers(params (int Id, bool Interested, long Rate)[] peers) =>
        peers.Select(p => new ChokeCandidate(p.Id, p.Interested, p.Rate)).ToList();

    [Fact]
    public void UnchokesTheFastestInterestedPeersPlusOneOptimistic()
    {
        var choker = new Choker(new Random(7), slots: 2);
        List<ChokeCandidate> peers = Peers((1, true, 100), (2, true, 500), (3, true, 300), (4, true, 10), (5, true, 20));

        HashSet<int> unchoked = choker.SelectUnchoked(peers);

        Assert.True(unchoked.Contains(2) && unchoked.Contains(3));    // best two by rate
        Assert.Equal(3, unchoked.Count);                              // plus one optimistic
        Assert.True(unchoked.Overlaps(new[] { 1, 4, 5 }));
    }

    [Fact]
    public void NeverUnchokesPeersThatAreNotInterested()
    {
        var choker = new Choker(new Random(7), slots: 4);

        HashSet<int> unchoked = choker.SelectUnchoked(Peers((1, false, 1000), (2, true, 1), (3, false, 500)));

        Assert.Equal(new[] { 2 }, unchoked.ToArray());
    }

    [Fact]
    public void FewPeersAreAllUnchokedWithoutDuplicatingTheOptimisticSlot()
    {
        var choker = new Choker(new Random(7), slots: 4);

        HashSet<int> unchoked = choker.SelectUnchoked(Peers((1, true, 5), (2, true, 6)));

        Assert.Equal(2, unchoked.Count);
    }

    [Fact]
    public void OptimisticSlotKeepsItsPeerForSeveralRoundsThenRotates()
    {
        var choker = new Choker(new Random(3), slots: 1, optimisticRotationRounds: 3);
        List<ChokeCandidate> peers = Peers((1, true, 1000), (2, true, 1), (3, true, 1), (4, true, 1), (5, true, 1));

        var optimistic = new List<int>();
        for (int round = 0; round < 7; round++)
            optimistic.Add(choker.SelectUnchoked(peers).Single(id => id != 1));

        Assert.Equal(optimistic[0], optimistic[1]);   // rounds 0-2 share one optimistic peer
        Assert.Equal(optimistic[0], optimistic[2]);
        Assert.Equal(optimistic[3], optimistic[4]);   // rounds 3-5 share the next
        Assert.Equal(optimistic[3], optimistic[5]);
    }

    [Fact]
    public void ReplacesAnOptimisticPeerThatLeft()
    {
        var choker = new Choker(new Random(3), slots: 1, optimisticRotationRounds: 100);
        List<ChokeCandidate> first = Peers((1, true, 1000), (2, true, 1), (3, true, 1));
        int optimistic = choker.SelectUnchoked(first).Single(id => id != 1);

        List<ChokeCandidate> after = first.Where(c => c.PeerId != optimistic).ToList();
        HashSet<int> unchoked = choker.SelectUnchoked(after);

        Assert.Equal(2, unchoked.Count);
        Assert.False(unchoked.Contains(optimistic));
    }

    [Fact]
    public void NoPeersMeansNoOneIsUnchoked()
    {
        Assert.Empty(new Choker(new Random(1)).SelectUnchoked([]));
    }
}

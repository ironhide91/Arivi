using System;
using System.Collections.Generic;
using System.Linq;

namespace Arivi.Torrents;

/// <param name="PeerId">The peer.</param>
/// <param name="Interested">Whether the peer wants data from us. Uninterested peers are never unchoked.</param>
/// <param name="Rate">Recent transfer volume in the direction that matters: bytes received from the peer while
/// downloading, bytes sent to the peer while seeding. Higher is better.</param>
public readonly record struct ChokeCandidate(int PeerId, bool Interested, long Rate);

/// <summary>
/// The classic BEP 3 unchoking policy. Call <see cref="SelectUnchoked"/> every few seconds: the best
/// <c>slots</c> interested peers by rate are unchoked, plus one "optimistic" interested peer, rotated every
/// few rounds, so newcomers get a chance to prove themselves.
/// </summary>
public sealed class Choker(Random random, int slots = 4, int optimisticRotationRounds = 3)
{
    private int _round;
    private int _optimisticPeer = -1;

    /// <summary>Returns the ids of the peers that should be unchoked; everyone else should be choked.</summary>
    public HashSet<int> SelectUnchoked(IReadOnlyList<ChokeCandidate> candidates)
    {
        List<ChokeCandidate> interested = candidates.Where(c => c.Interested).OrderByDescending(c => c.Rate).ToList();

        var unchoked = new HashSet<int>();
        foreach (ChokeCandidate candidate in interested.Take(slots))
            unchoked.Add(candidate.PeerId);

        bool optimisticStillValid = interested.Any(c => c.PeerId == _optimisticPeer) && !unchoked.Contains(_optimisticPeer);
        if (_round % Math.Max(1, optimisticRotationRounds) == 0 || !optimisticStillValid)
        {
            List<ChokeCandidate> pool = interested.Where(c => !unchoked.Contains(c.PeerId)).ToList();
            _optimisticPeer = pool.Count == 0 ? -1 : pool[random.Next(pool.Count)].PeerId;
        }

        if (_optimisticPeer >= 0)
            unchoked.Add(_optimisticPeer);

        _round++;
        return unchoked;
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using Akka.Actor;
using Akka.TestKit;
using Arivi.MetaInfo;
using Arivi.Tests.Support;
using Arivi.Trackers;
using Xunit;
using Xunit.Abstractions;

namespace Arivi.Tests.Trackers;

public class TrackerFsmTests(ITestOutputHelper output) : ArivaTestKit(output)
{
    private static readonly TrackerTimings Timings = new(DefaultIntervalMs: 60_000, BackoffBaseMs: 1000, BackoffMaxMs: 8000);
    private static readonly Torrent Torrent = TestTorrents.Single(TestTorrents.Content(1000), 256);

    private sealed record Rig(TestFSMRef<TrackerFsm, TrackerState, TrackerData> Fsm, ScriptedTrackerClient Client)
    {
        public TrackerState State => Fsm.StateName;
        public IReadOnlyList<AnnounceRequest> Calls => Client.Calls;
        public void Tell(object message) => Fsm.Tell(message);
    }

    private Rig Make(params string[][] tiers)
    {
        var client = new ScriptedTrackerClient();
        IActorRef owner = TestActor;
        InfoHash infoHash = Torrent.InfoHash;
        byte[] peerId = FakePeers.PeerId('T');
        IReadOnlyList<IReadOnlyList<string>> tierList = tiers.Select(t => (IReadOnlyList<string>)t).ToList();

        Props props = Props.Create(() => new TrackerFsm(owner, client, infoHash, peerId, 6881, 50, tierList, Timings));
        return new Rig(new TestFSMRef<TrackerFsm, TrackerState, TrackerData>(Sys, props), client);
    }

    // A response arrives on another thread (the announce task), so wait for the actor to take it in.
    private void AwaitState(Rig rig, TrackerState state) => AwaitAssert(() => Assert.Equal(state, rig.State));
    private void AwaitCalls(Rig rig, int count) => AwaitAssert(() => Assert.Equal(count, rig.Calls.Count));

    [Fact]
    public void StartsWithAStartedAnnounceToTheFirstTracker()
    {
        Rig rig = Make(["http://a"], ["http://b"]);
        Assert.Equal(TrackerState.Idle, rig.State);

        rig.Tell(new TrackerStart());

        Assert.Equal(TrackerState.Announcing, rig.State);
        AwaitCalls(rig, 1);
        Assert.Equal(("http://a", AnnounceEvent.Started), (rig.Calls[0].Url, rig.Calls[0].Event));
        Assert.Equal(6881, rig.Calls[0].Port);
        Assert.Equal(50, rig.Calls[0].NumWant);
    }

    [Fact]
    public void WithoutTrackersNothingEverHappens()
    {
        Rig rig = Make();

        rig.Tell(new TrackerStart());
        rig.Tell(new TrackerCompleted());

        Assert.Equal(TrackerState.Idle, rig.State);
        Assert.Empty(rig.Calls);
        Assert.False(rig.Fsm.UnderlyingActor.HasTrackers);
    }

    [Fact]
    public void StoppingBeforeEverStartingSaysNothingToTheTracker()
    {
        Rig rig = Make(["http://a"]);

        rig.Tell(new TrackerStop());

        Assert.Equal(TrackerState.Stopped, rig.State);
        Assert.Empty(rig.Calls);
    }

    [Fact]
    public void ReportsTheTransferTotalsInEveryAnnounce()
    {
        Rig rig = Make(["http://a"]);
        rig.Tell(new StatsUpdate(5, 10, 1000));

        rig.Tell(new TrackerStart());

        AwaitCalls(rig, 1);
        Assert.Equal((5L, 10L, 1000L), (rig.Calls[0].Uploaded, rig.Calls[0].Downloaded, rig.Calls[0].Left));
    }

    [Fact]
    public void ForwardsTheReturnedPeersToItsOwnerAndWaitsForTheInterval()
    {
        Rig rig = Make(["http://a"]);
        rig.Tell(new TrackerStart());
        AwaitCalls(rig, 1);
        var peer = new IPEndPoint(IPAddress.Parse("10.0.0.1"), 6881);

        rig.Client.Succeed(30, 0, peer);

        AwaitState(rig, TrackerState.Waiting);
        Assert.Equal(new[] { peer }, ExpectMsg<PeersDiscovered>().Peers.ToArray());

        Advance(29_000);
        Assert.Single(rig.Calls);                              // not yet

        Advance(1000);
        AwaitCalls(rig, 2);
        Assert.Equal(AnnounceEvent.None, rig.Calls[1].Event);  // Started is only for the first announce
        Assert.Equal(TrackerState.Announcing, rig.State);
    }

    [Fact]
    public void UsesTheDefaultIntervalWhenTheTrackerGivesNoneAndHonoursMinInterval()
    {
        Rig none = Make(["http://a"]);
        none.Tell(new TrackerStart());
        AwaitCalls(none, 1);
        none.Client.Succeed();
        AwaitState(none, TrackerState.Waiting);
        Advance(59_999);
        Assert.Single(none.Calls);
        Advance(1);
        AwaitCalls(none, 2);

        Rig min = Make(["http://a"]);
        min.Tell(new TrackerStart());
        AwaitCalls(min, 1);
        min.Client.Succeed(intervalSeconds: 10, minSeconds: 120);
        AwaitState(min, TrackerState.Waiting);
        Advance(119_999);
        Assert.Single(min.Calls);
        Advance(1);
        AwaitCalls(min, 2);
    }

    [Fact]
    public void TrafficToTheActorDoesNotPostponeTheNextAnnounce()
    {
        // Akka resets a state timeout on every message; named timers are immune. Regular StatsUpdates must not starve the interval.
        Rig rig = Make(["http://a"]);
        rig.Tell(new TrackerStart());
        AwaitCalls(rig, 1);
        rig.Client.Succeed(10);
        AwaitState(rig, TrackerState.Waiting);

        for (int second = 0; second < 10; second++)
        {
            rig.Tell(new StatsUpdate(second, second, second));
            Advance(1000);
        }

        AwaitCalls(rig, 2);
    }

    [Fact]
    public void FailureMovesOnToTheNextTrackerAndThenBacksOffExponentially()
    {
        Rig rig = Make(["http://a", "http://b"], ["http://c"]);
        rig.Tell(new TrackerStart());
        AwaitCalls(rig, 1);

        rig.Client.Fail();
        AwaitCalls(rig, 2);
        Assert.Equal("http://b", rig.Calls[1].Url);                     // next in the tier

        rig.Client.Fail();
        AwaitCalls(rig, 3);
        Assert.Equal("http://c", rig.Calls[2].Url);                     // then the next tier

        rig.Client.Fail();                                              // everyone failed
        AwaitState(rig, TrackerState.Backoff);

        Advance(999);
        Assert.Equal(3, rig.Calls.Count);
        Advance(1);
        AwaitCalls(rig, 4);
        Assert.Equal("http://a", rig.Calls[3].Url);                     // a new round starts at the top; the first delay was 1s

        rig.Client.Fail();                                              // each failure issues the next announce asynchronously
        AwaitCalls(rig, 5);
        rig.Client.Fail();
        AwaitCalls(rig, 6);
        rig.Client.Fail();
        AwaitState(rig, TrackerState.Backoff);
        Advance(1999);
        Assert.Equal(6, rig.Calls.Count);
        Advance(1);                                                     // second failed round: 2s
        AwaitCalls(rig, 7);
    }

    [Fact]
    public void BackoffIsCapped()
    {
        Rig rig = Make(["http://a"]);
        rig.Tell(new TrackerStart());
        AwaitCalls(rig, 1);

        for (int round = 1; round <= 8; round++)
        {
            rig.Client.Fail();
            AwaitState(rig, TrackerState.Backoff);
            Advance(8000);                                              // never longer than BackoffMaxMs
            AwaitCalls(rig, round + 1);
        }
    }

    [Fact]
    public void AWorkingTrackerIsPromotedToTheFrontOfItsTier()
    {
        Rig rig = Make(["http://a", "http://b"]);
        rig.Tell(new TrackerStart());
        AwaitCalls(rig, 1);
        rig.Client.Fail();                                              // a failed, b is being tried
        AwaitCalls(rig, 2);

        rig.Client.Succeed(intervalSeconds: 5);
        AwaitState(rig, TrackerState.Waiting);

        Assert.Equal("http://b", rig.Fsm.UnderlyingActor.CurrentUrl(rig.Fsm.StateData));
        Advance(5000);
        AwaitCalls(rig, 3);
        Assert.Equal("http://b", rig.Calls[2].Url);                     // the next announce goes to the one that worked
    }

    [Fact]
    public void CompletedAnnouncesImmediatelyWhenWaiting()
    {
        Rig rig = Make(["http://a"]);
        rig.Tell(new TrackerStart());
        AwaitCalls(rig, 1);
        rig.Client.Succeed(600);
        AwaitState(rig, TrackerState.Waiting);

        rig.Tell(new TrackerCompleted());

        AwaitCalls(rig, 2);
        Assert.Equal(AnnounceEvent.Completed, rig.Calls[1].Event);
    }

    [Fact]
    public void CompletedDuringAnAnnounceIsSentRightAfterItIsAnswered()
    {
        Rig rig = Make(["http://a"]);
        rig.Tell(new TrackerStart());
        AwaitCalls(rig, 1);

        rig.Tell(new TrackerCompleted());                               // Started is still in flight
        Assert.Single(rig.Calls);

        rig.Client.Succeed(600);

        AwaitCalls(rig, 2);
        Assert.Equal(AnnounceEvent.Completed, rig.Calls[1].Event);
    }

    [Fact]
    public void StopSaysGoodbyeOnceAndCanBeStartedAgain()
    {
        Rig rig = Make(["http://a"]);
        rig.Tell(new TrackerStart());
        AwaitCalls(rig, 1);
        rig.Client.Succeed(600);
        AwaitState(rig, TrackerState.Waiting);

        rig.Tell(new TrackerStop());

        Assert.Equal(TrackerState.Stopped, rig.State);
        AwaitCalls(rig, 2);
        Assert.Equal(AnnounceEvent.Stopped, rig.Calls[1].Event);

        rig.Tell(new TrackerCompleted());                               // ignored while stopped
        rig.Tell(new TrackerStop());
        Advance(10_000_000);
        Assert.Equal(2, rig.Calls.Count);

        rig.Tell(new TrackerStart());                                   // a restarted torrent announces Started again
        AwaitCalls(rig, 3);
        Assert.Equal(AnnounceEvent.Started, rig.Calls[2].Event);
        Assert.Equal(TrackerState.Announcing, rig.State);
    }

    [Fact]
    public void StrayResultsAreIgnored()
    {
        Rig rig = Make(["http://a"]);

        rig.Tell(new AnnounceSucceeded(new AnnounceResponse(true, null, TimeSpan.Zero, TimeSpan.Zero, [])));   // nothing was in flight
        rig.Tell(new AnnounceFailed("x"));

        Assert.Equal(TrackerState.Idle, rig.State);
        NoMessage();
    }

    [Fact]
    public void TiersComeFromTheAnnounceListElseTheSingleAnnounceUrl()
    {
        byte[] content = TestTorrents.Content(1000);

        var withList = TestTorrents.Single(content, 256, "a.bin", ["http://a", "http://b"], ["http://c"]);
        List<IReadOnlyList<string>> tiers = TrackerFsm.TiersFor(withList, new Random(1));
        Assert.Equal(2, tiers.Count);
        Assert.Equal(new[] { "http://a", "http://b" }, tiers[0].OrderBy(u => u).ToArray());     // shuffled, so compare as a set
        Assert.Equal(new[] { "http://c" }, tiers[1].ToArray());

        Assert.Empty(TrackerFsm.TiersFor(TestTorrents.Single(content, 256), new Random(1)));
    }
}

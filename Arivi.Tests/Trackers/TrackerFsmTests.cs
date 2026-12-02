using System;
using System.Collections.Generic;
using System.Linq;
using Arivi.Tests.Support;
using Arivi.Trackers;
using Xunit;

namespace Arivi.Tests.Trackers;

public class TrackerFsmTests
{
    private static readonly TrackerTimings Timings = new(DefaultIntervalMs: 60_000, BackoffBaseMs: 1000, BackoffMaxMs: 8000);

    private static TrackerFsm Make(params string[][] tiers) => new(tiers, Timings);

    private static AnnounceResponse Ok(int intervalSeconds = 0, int minSeconds = 0) =>
        new(true, null, TimeSpan.FromSeconds(intervalSeconds), TimeSpan.FromSeconds(minSeconds), []);

    private static List<TrackerCommand> Feed(TrackerFsm fsm, TrackerInput input, long now = 0)
    {
        var commands = new List<TrackerCommand>();
        fsm.Handle(input, now, commands);
        return commands;
    }

    private static List<TrackerCommand> Tick(TrackerFsm fsm, long now)
    {
        var commands = new List<TrackerCommand>();
        fsm.Tick(now, commands);
        return commands;
    }

    private static SendAnnounce Only(List<TrackerCommand> commands) => Assert.IsType<SendAnnounce>(Assert.Single(commands));

    [Fact]
    public void StartsWithAStartedAnnounceToTheFirstTracker()
    {
        TrackerFsm fsm = Make(["http://a"], ["http://b"]);
        Assert.Equal(TrackerState.Idle, fsm.State);

        SendAnnounce announce = Only(Feed(fsm, new TrackerStart()));

        Assert.Equal(("http://a", AnnounceEvent.Started), (announce.Url, announce.Event));
        Assert.Equal(TrackerState.Announcing, fsm.State);
    }

    [Fact]
    public void WithoutTrackersNothingEverHappens()
    {
        TrackerFsm fsm = Make();

        Assert.False(fsm.HasTrackers);
        Assert.Empty(Feed(fsm, new TrackerStart()));
        Assert.Equal(TrackerState.Idle, fsm.State);
        Assert.Empty(Feed(fsm, new TrackerStop()));
    }

    [Fact]
    public void WaitsForTheTrackersIntervalThenAnnouncesRegularly()
    {
        TrackerFsm fsm = Make(["http://a"]);
        Feed(fsm, new TrackerStart(), now: 0);

        Assert.Empty(Feed(fsm, new AnnounceSucceeded(Ok(intervalSeconds: 30)), now: 100));
        Assert.Equal(TrackerState.Waiting, fsm.State);

        Assert.Empty(Tick(fsm, 30_099));
        SendAnnounce next = Only(Tick(fsm, 30_100));
        Assert.Equal(AnnounceEvent.None, next.Event);                // Started is only for the first announce
        Assert.Equal(TrackerState.Announcing, fsm.State);
    }

    [Fact]
    public void UsesTheDefaultIntervalWhenTheTrackerGivesNoneAndHonoursMinInterval()
    {
        TrackerFsm none = Make(["http://a"]);
        Feed(none, new TrackerStart());
        Feed(none, new AnnounceSucceeded(Ok()), now: 0);
        Assert.Empty(Tick(none, 59_999));
        Assert.Single(Tick(none, 60_000));

        TrackerFsm min = Make(["http://a"]);
        Feed(min, new TrackerStart());
        Feed(min, new AnnounceSucceeded(Ok(intervalSeconds: 10, minSeconds: 120)), now: 0);
        Assert.Empty(Tick(min, 119_999));
        Assert.Single(Tick(min, 120_000));
    }

    [Fact]
    public void FailureMovesOnToTheNextTrackerAndThenBacksOffExponentially()
    {
        TrackerFsm fsm = Make(["http://a", "http://b"], ["http://c"]);
        Feed(fsm, new TrackerStart());

        Assert.Equal("http://b", Only(Feed(fsm, new AnnounceFailed("x"))).Url);      // next in the tier
        Assert.Equal("http://c", Only(Feed(fsm, new AnnounceFailed("x"))).Url);      // then the next tier
        Assert.Empty(Feed(fsm, new AnnounceFailed("x"), now: 1000));                 // everyone failed
        Assert.Equal(TrackerState.Backoff, fsm.State);

        Assert.Empty(Tick(fsm, 1999));
        Assert.Equal("http://a", Only(Tick(fsm, 2000)).Url);                         // a new round starts at the top; first delay was 1s

        Feed(fsm, new AnnounceFailed("x"));
        Feed(fsm, new AnnounceFailed("x"));
        Feed(fsm, new AnnounceFailed("x"), now: 10_000);                             // second failed round: 2s
        Assert.Empty(Tick(fsm, 11_999));
        Assert.Single(Tick(fsm, 12_000));
    }

    [Fact]
    public void BackoffIsCapped()
    {
        TrackerFsm fsm = Make(["http://a"]);
        Feed(fsm, new TrackerStart());

        long now = 0;
        for (int round = 0; round < 10; round++)
        {
            Feed(fsm, new AnnounceFailed("x"), now);
            now += 8000;                                       // the cap: never longer than BackoffMaxMs
            Assert.Single(Tick(fsm, now));
        }
    }

    [Fact]
    public void AWorkingTrackerIsPromotedToTheFrontOfItsTier()
    {
        TrackerFsm fsm = Make(["http://a", "http://b"]);
        Feed(fsm, new TrackerStart());
        Feed(fsm, new AnnounceFailed("x"));                     // a failed, b is now being tried
        Feed(fsm, new AnnounceSucceeded(Ok(intervalSeconds: 5)), now: 0);

        Assert.Equal("http://b", fsm.CurrentUrl);
        Assert.Equal("http://b", Only(Tick(fsm, 5000)).Url);   // next announce goes to the one that worked
    }

    [Fact]
    public void CompletedAnnouncesImmediatelyOrAfterTheCurrentAnnounce()
    {
        TrackerFsm waiting = Make(["http://a"]);
        Feed(waiting, new TrackerStart());
        Feed(waiting, new AnnounceSucceeded(Ok(intervalSeconds: 600)));
        Assert.Equal(AnnounceEvent.Completed, Only(Feed(waiting, new TrackerCompleted())).Event);

        TrackerFsm busy = Make(["http://a"]);
        Feed(busy, new TrackerStart());
        Assert.Empty(Feed(busy, new TrackerCompleted()));                              // Started is still in flight
        Assert.Equal(AnnounceEvent.Completed, Only(Feed(busy, new AnnounceSucceeded(Ok(intervalSeconds: 600)))).Event);
    }

    [Fact]
    public void StopSaysGoodbyeOnceAndThenIgnoresEverything()
    {
        TrackerFsm fsm = Make(["http://a"]);
        Feed(fsm, new TrackerStart());
        Feed(fsm, new AnnounceSucceeded(Ok(intervalSeconds: 600)));

        Assert.Equal(AnnounceEvent.Stopped, Only(Feed(fsm, new TrackerStop())).Event);
        Assert.Equal(TrackerState.Stopped, fsm.State);

        Assert.Empty(Feed(fsm, new TrackerStart()));
        Assert.Empty(Feed(fsm, new TrackerCompleted()));
        Assert.Empty(Tick(fsm, 10_000_000));
        Assert.Empty(Feed(fsm, new TrackerStop()));
    }

    [Fact]
    public void StrayResultsAreIgnored()
    {
        TrackerFsm fsm = Make(["http://a"]);

        Assert.Empty(Feed(fsm, new AnnounceSucceeded(Ok())));      // nothing was in flight
        Assert.Empty(Feed(fsm, new AnnounceFailed("x")));
        Assert.Equal(TrackerState.Idle, fsm.State);
    }

    [Fact]
    public void TiersComeFromTheAnnounceListElseTheSingleAnnounceUrl()
    {
        var content = TestTorrents.Content(1000);

        var withList = TestTorrents.Single(content, 256, "a.bin", ["http://a", "http://b"], ["http://c"]);
        List<List<string>> tiers = TrackerFsm.TiersFor(withList, new Random(1));
        Assert.Equal(2, tiers.Count);
        Assert.Equal(new[] { "http://a", "http://b" }, tiers[0].OrderBy(u => u).ToArray());   // shuffled, so compare as a set
        Assert.Equal(new[] { "http://c" }, tiers[1].ToArray());

        var none = TestTorrents.Single(content, 256);
        Assert.Empty(TrackerFsm.TiersFor(none, new Random(1)));
    }
}

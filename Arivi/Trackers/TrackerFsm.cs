using System;
using System.Collections.Generic;
using System.Net;
using Akka.Actor;
using Arivi.MetaInfo;

namespace Arivi.Trackers;

public enum TrackerState
{
    /// <summary>Not started (or there are no trackers).</summary>
    Idle,

    /// <summary>An announce is in flight.</summary>
    Announcing,

    /// <summary>Last announce worked; waiting for the tracker's interval to pass.</summary>
    Waiting,

    /// <summary>Every tracker failed; waiting out an exponential delay before trying again.</summary>
    Backoff,

    /// <summary>Told the trackers we are leaving. A new <see cref="TrackerStart"/> begins again.</summary>
    Stopped,
}

// ------------------------------------------------------------------ messages in

public sealed record TrackerStart;
public sealed record TrackerCompleted;
public sealed record TrackerStop;

/// <summary>The latest transfer totals, sent by the torrent so every announce can report them.</summary>
public sealed record StatsUpdate(long Uploaded, long Downloaded, long Left);

// Results of an announce, posted back to the actor by the task that ran it.
public sealed record AnnounceSucceeded(AnnounceResponse Response);
public sealed record AnnounceFailed(string Reason);

// ------------------------------------------------------------------ messages out

/// <summary>Peers a tracker returned, sent to the owner after each successful announce.</summary>
public sealed record PeersDiscovered(IReadOnlyList<IPEndPoint> Peers);

/// <param name="DefaultIntervalMs">Used when a tracker gives no interval.</param>
/// <param name="BackoffBaseMs">First delay after every tracker failed; doubles each failed round.</param>
/// <param name="BackoffMaxMs">Cap for the delay.</param>
public sealed record TrackerTimings(int DefaultIntervalMs = 1_800_000, int BackoffBaseMs = 15_000, int BackoffMaxMs = 900_000);

/// <summary>What the tracker FSM remembers between messages.</summary>
public sealed record TrackerData
{
    /// <summary>The event the next announce carries: Started until one succeeds, then None.</summary>
    public AnnounceEvent Event { get; init; } = AnnounceEvent.Started;

    /// <summary>An event (Completed) that arrived mid-announce and is sent as soon as that announce is answered.</summary>
    public AnnounceEvent? Pending { get; init; }

    public int Tier { get; init; }
    public int Index { get; init; }
    public int FailedRounds { get; init; }
    public long Uploaded { get; init; }
    public long Downloaded { get; init; }
    public long Left { get; init; }
}

/// <summary>
/// The announce lifecycle for one torrent across its tiered trackers (BEP 12), as an Akka FSM:
/// try trackers in tier order, move a working tracker to the front of its tier, wait the tracker's interval,
/// and back off exponentially when all fail.
/// <para>
/// Waits use <em>named timers</em>, not state timeouts: Akka resets a state timeout on every message, and this actor
/// receives <see cref="StatsUpdate"/> regularly, which would postpone the next announce forever.
/// </para>
/// </summary>
public sealed class TrackerFsm : FSM<TrackerState, TrackerData>
{
    private sealed record AnnounceDue;

    private const string TimerName = "announce";

    private readonly IActorRef _owner;
    private readonly ITrackerClient _client;
    private readonly InfoHash _infoHash;
    private readonly byte[] _peerId;
    private readonly int _port;
    private readonly int _numWant;
    private readonly TrackerTimings _timings;
    private readonly List<List<string>> _tiers = [];
    private readonly System.Threading.CancellationTokenSource _cts = new();

    /// <param name="owner">Receives <see cref="PeersDiscovered"/>.</param>
    /// <param name="tiers">Trackers by tier (see <see cref="TiersFor"/>); empty tiers are ignored.</param>
    public TrackerFsm(
        IActorRef owner,
        ITrackerClient client,
        InfoHash infoHash,
        byte[] peerId,
        int port,
        int numWant,
        IReadOnlyList<IReadOnlyList<string>> tiers,
        TrackerTimings timings)
    {
        _owner = owner;
        _client = client;
        _infoHash = infoHash;
        _peerId = peerId;
        _port = port;
        _numWant = numWant;
        _timings = timings;

        foreach (IReadOnlyList<string> tier in tiers)
        {
            if (tier.Count > 0)
                _tiers.Add([.. tier]);
        }

        StartWith(TrackerState.Idle, new TrackerData());

        When(TrackerState.Idle, OnIdleOrStopped);
        When(TrackerState.Stopped, OnIdleOrStopped);
        When(TrackerState.Announcing, OnAnnouncing);
        When(TrackerState.Waiting, OnWaiting);
        When(TrackerState.Backoff, OnWaiting);
        WhenUnhandled(OnUnhandled);

        Initialize();
    }

    /// <summary>The tiers to use for a torrent: its announce-list, else its single announce URL. Each tier is shuffled, as BEP 12 asks.</summary>
    public static List<IReadOnlyList<string>> TiersFor(Torrent torrent, Random random)
    {
        var tiers = new List<IReadOnlyList<string>>();

        foreach (IReadOnlyList<string> tier in torrent.TrackerTiers)
        {
            var urls = new List<string>(tier);
            for (int i = urls.Count - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                (urls[i], urls[j]) = (urls[j], urls[i]);
            }

            tiers.Add(urls);
        }

        if (tiers.Count == 0 && torrent.AnnounceUrl.Length > 0)
            tiers.Add([torrent.AnnounceUrl]);

        return tiers;
    }

    public bool HasTrackers => _tiers.Count > 0;

    /// <summary>The tracker the current or next announce goes to.</summary>
    public string CurrentUrl(TrackerData data) => HasTrackers ? _tiers[data.Tier][data.Index] : null;

    protected override void PostStop()
    {
        _cts.Cancel();
        base.PostStop();
    }

    // ---------------------------------------------------------------- Idle / Stopped

    private State<TrackerState, TrackerData> OnIdleOrStopped(Event<TrackerData> e)
    {
        switch (e.FsmEvent)
        {
            case TrackerStart when HasTrackers:
                return BeginRound(e.StateData with { Event = AnnounceEvent.Started, Pending = null, FailedRounds = 0 });

            case TrackerStop when StateName == TrackerState.Idle:
                return GoTo(TrackerState.Stopped);

            default:
                return null;
        }
    }

    // ---------------------------------------------------------------- Announcing

    private State<TrackerState, TrackerData> OnAnnouncing(Event<TrackerData> e)
    {
        TrackerData data = e.StateData;

        switch (e.FsmEvent)
        {
            case AnnounceSucceeded succeeded:
                return OnSuccess(succeeded.Response, data);

            case AnnounceFailed:
                return OnFailure(data);

            case TrackerCompleted:
                // Sent as soon as the current announce is answered.
                return Stay().Using(data with { Pending = AnnounceEvent.Completed });

            case TrackerStop:
                return Leave(data);

            default:
                return null;
        }
    }

    private State<TrackerState, TrackerData> OnSuccess(AnnounceResponse response, TrackerData data)
    {
        // Working trackers move to the front of their tier so they are tried first next time.
        List<string> tier = _tiers[data.Tier];
        string url = tier[data.Index];
        tier.RemoveAt(data.Index);
        tier.Insert(0, url);

        data = data with { Index = 0, FailedRounds = 0, Event = AnnounceEvent.None };
        _owner.Tell(new PeersDiscovered(response.Peers));

        if (data.Pending is { } pending)
            return BeginRound(data with { Event = pending, Pending = null });

        TimeSpan interval = response.Interval > response.MinInterval ? response.Interval : response.MinInterval;
        if (interval <= TimeSpan.Zero)
            interval = TimeSpan.FromMilliseconds(_timings.DefaultIntervalMs);

        SetTimer(TimerName, new AnnounceDue(), interval);
        return GoTo(TrackerState.Waiting).Using(data);
    }

    private State<TrackerState, TrackerData> OnFailure(TrackerData data)
    {
        if (TryAdvance(ref data))
        {
            Announce(data);
            return Stay().Using(data);
        }

        // Every tracker failed this round.
        int rounds = data.FailedRounds + 1;
        long delay = Math.Min((long)_timings.BackoffBaseMs << Math.Min(rounds - 1, 20), _timings.BackoffMaxMs);

        SetTimer(TimerName, new AnnounceDue(), TimeSpan.FromMilliseconds(delay));
        return GoTo(TrackerState.Backoff).Using(data with { FailedRounds = rounds, Pending = null });
    }

    // Next tracker in the current tier, else the first of the next tier.
    private bool TryAdvance(ref TrackerData data)
    {
        if (data.Index + 1 < _tiers[data.Tier].Count)
        {
            data = data with { Index = data.Index + 1 };
            return true;
        }

        if (data.Tier + 1 < _tiers.Count)
        {
            data = data with { Tier = data.Tier + 1, Index = 0 };
            return true;
        }

        return false;
    }

    // ---------------------------------------------------------------- Waiting / Backoff

    private State<TrackerState, TrackerData> OnWaiting(Event<TrackerData> e)
    {
        switch (e.FsmEvent)
        {
            case AnnounceDue:
                return BeginRound(e.StateData);

            case TrackerCompleted:
                return BeginRound(e.StateData with { Event = AnnounceEvent.Completed });

            case TrackerStop:
                return Leave(e.StateData);

            default:
                return null;
        }
    }

    // ---------------------------------------------------------------- anything else

    private State<TrackerState, TrackerData> OnUnhandled(Event<TrackerData> e) => e.FsmEvent switch
    {
        StatsUpdate stats => Stay().Using(e.StateData with { Uploaded = stats.Uploaded, Downloaded = stats.Downloaded, Left = stats.Left }),
        _ => Stay(),    // stray results of an announce we no longer care about, or inputs that do not apply now
    };

    // ---------------------------------------------------------------- helpers

    private State<TrackerState, TrackerData> BeginRound(TrackerData data)
    {
        CancelTimer(TimerName);
        data = data with { Tier = 0, Index = 0 };
        Announce(data);
        return GoTo(TrackerState.Announcing).Using(data);
    }

    // Tell the tracker we are leaving (best effort: nobody waits for the answer), then stop announcing.
    private State<TrackerState, TrackerData> Leave(TrackerData data)
    {
        CancelTimer(TimerName);
        Announce(data with { Event = AnnounceEvent.Stopped });
        return GoTo(TrackerState.Stopped).Using(data with { Pending = null });
    }

    private void Announce(TrackerData data)
    {
        var request = new AnnounceRequest(
            CurrentUrl(data), _infoHash, _peerId, _port, data.Uploaded, data.Downloaded, data.Left, data.Event, _numWant);

        _client.AnnounceAsync(request, _cts.Token).AsTask().PipeTo(
            Self,
            success: response => response.Success ? new AnnounceSucceeded(response) : new AnnounceFailed(response.Error),
            failure: ex => new AnnounceFailed(ex.Message));
    }
}

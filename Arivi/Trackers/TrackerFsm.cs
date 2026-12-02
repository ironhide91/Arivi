using System;
using System.Collections.Generic;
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

    /// <summary>Told the trackers we are leaving. Terminal.</summary>
    Stopped,
}

public abstract record TrackerInput;
public sealed record TrackerStart : TrackerInput;
public sealed record TrackerCompleted : TrackerInput;
public sealed record TrackerStop : TrackerInput;
public sealed record AnnounceSucceeded(AnnounceResponse Response) : TrackerInput;
public sealed record AnnounceFailed(string Reason) : TrackerInput;

public abstract record TrackerCommand;

/// <summary>Announce to <paramref name="Url"/>. The caller reports the outcome back as AnnounceSucceeded/AnnounceFailed.</summary>
public sealed record SendAnnounce(string Url, AnnounceEvent Event) : TrackerCommand;

/// <param name="DefaultIntervalMs">Used when a tracker gives no interval.</param>
/// <param name="BackoffBaseMs">First delay after every tracker failed; doubles each failed round.</param>
/// <param name="BackoffMaxMs">Cap for the delay.</param>
public sealed record TrackerTimings(int DefaultIntervalMs = 1_800_000, int BackoffBaseMs = 15_000, int BackoffMaxMs = 900_000);

/// <summary>
/// The announce lifecycle for one torrent across its tiered trackers (BEP 12): try trackers in tier order, move a
/// working tracker to the front of its tier, wait the tracker's interval, and back off exponentially when all fail.
/// Pure like the other state machines: no I/O, no timers, no exceptions.
/// </summary>
public sealed class TrackerFsm
{
    private readonly List<List<string>> _tiers;
    private readonly TrackerTimings _timings;

    private int _tier;
    private int _index;
    private int _failedRounds;
    private long _nextAt;
    private AnnounceEvent _event = AnnounceEvent.Started;
    private AnnounceEvent? _pending;

    public TrackerFsm(IEnumerable<IEnumerable<string>> tiers, TrackerTimings timings)
    {
        _timings = timings;
        _tiers = [];

        foreach (IEnumerable<string> tier in tiers)
        {
            var urls = new List<string>(tier);
            if (urls.Count > 0)
                _tiers.Add(urls);
        }
    }

    /// <summary>The tiers to use for a torrent: its announce-list, else its single announce URL. Each tier is shuffled, as BEP 12 asks.</summary>
    public static List<List<string>> TiersFor(Torrent torrent, Random random)
    {
        var tiers = new List<List<string>>();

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

    public TrackerState State { get; private set; } = TrackerState.Idle;

    public bool HasTrackers => _tiers.Count > 0;

    /// <summary>The tracker the current or next announce goes to.</summary>
    public string CurrentUrl => HasTrackers ? _tiers[_tier][_index] : null;

    public void Handle(TrackerInput input, long nowMs, List<TrackerCommand> output)
    {
        if (State == TrackerState.Stopped)
            return;

        switch (input)
        {
            case TrackerStart when State == TrackerState.Idle && HasTrackers:
                _event = AnnounceEvent.Started;
                BeginRound(output);
                break;

            case TrackerCompleted:
                if (State == TrackerState.Announcing)
                {
                    _pending = AnnounceEvent.Completed;   // sent as soon as the current announce is answered
                }
                else if (State is TrackerState.Waiting or TrackerState.Backoff)
                {
                    _event = AnnounceEvent.Completed;
                    BeginRound(output);
                }
                break;

            case TrackerStop:
                if (State != TrackerState.Idle)
                    output.Add(new SendAnnounce(CurrentUrl, AnnounceEvent.Stopped));

                State = TrackerState.Stopped;
                break;

            case AnnounceSucceeded succeeded when State == TrackerState.Announcing:
                OnSuccess(succeeded.Response, nowMs, output);
                break;

            case AnnounceFailed when State == TrackerState.Announcing:
                OnFailure(nowMs, output);
                break;
        }
    }

    public void Tick(long nowMs, List<TrackerCommand> output)
    {
        if (State is TrackerState.Waiting or TrackerState.Backoff && nowMs >= _nextAt)
            BeginRound(output);
    }

    private void BeginRound(List<TrackerCommand> output)
    {
        _tier = 0;
        _index = 0;
        State = TrackerState.Announcing;
        output.Add(new SendAnnounce(CurrentUrl, _event));
    }

    private void OnSuccess(AnnounceResponse response, long nowMs, List<TrackerCommand> output)
    {
        // Working trackers move to the front of their tier so they are tried first next time.
        List<string> tier = _tiers[_tier];
        string url = tier[_index];
        tier.RemoveAt(_index);
        tier.Insert(0, url);
        _index = 0;

        _failedRounds = 0;
        _event = AnnounceEvent.None;

        TimeSpan interval = response.Interval > response.MinInterval ? response.Interval : response.MinInterval;
        int intervalMs = interval > TimeSpan.Zero ? (int)Math.Min(interval.TotalMilliseconds, int.MaxValue) : _timings.DefaultIntervalMs;
        _nextAt = nowMs + intervalMs;
        State = TrackerState.Waiting;

        if (_pending is { } pending)
        {
            _pending = null;
            _event = pending;
            BeginRound(output);
        }
    }

    private void OnFailure(long nowMs, List<TrackerCommand> output)
    {
        if (TryAdvance())
        {
            output.Add(new SendAnnounce(CurrentUrl, _event));
            return;
        }

        // Every tracker failed this round.
        _failedRounds++;
        long delay = Math.Min((long)_timings.BackoffBaseMs << Math.Min(_failedRounds - 1, 20), _timings.BackoffMaxMs);
        _nextAt = nowMs + delay;
        State = TrackerState.Backoff;
        _pending = null;
    }

    // Next tracker in the current tier, else the first of the next tier.
    private bool TryAdvance()
    {
        if (_index + 1 < _tiers[_tier].Count)
        {
            _index++;
            return true;
        }

        if (_tier + 1 < _tiers.Count)
        {
            _tier++;
            _index = 0;
            return true;
        }

        return false;
    }
}

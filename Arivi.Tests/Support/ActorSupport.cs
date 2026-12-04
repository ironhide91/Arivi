using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.TestKit;
using Arivi.Peers;
using Arivi.Trackers;
using Arivi.Wire;
using Xunit.Abstractions;

namespace Arivi.Tests.Support;

/// <summary>
/// Base for actor tests. The system runs on Akka's <see cref="TestScheduler"/>, so timers (state timeouts, named timers,
/// repeating timers) fire only when a test calls <see cref="Advance"/>: no sleeping, no flakiness.
/// </summary>
public abstract class ArivaTestKit : Akka.TestKit.Xunit2.TestKit
{
    private static readonly Config TestConfig = ConfigurationFactory.ParseString("""
        akka.scheduler.implementation = "Akka.TestKit.TestScheduler, Akka.TestKit"
        akka.loglevel = WARNING
        """);

    protected ArivaTestKit(ITestOutputHelper output) : base(TestConfig, output: output)
    {
    }

    /// <summary>The clock actors read. It only moves in <see cref="Advance"/>, together with the scheduler.</summary>
    internal ManualClock Clock { get; } = new();

    /// <summary>Moves virtual time forward: first the clock (so handlers see the new time), then the scheduler (so timers fire).</summary>
    protected void Advance(TimeSpan time)
    {
        Clock.Advance(time);
        ((TestScheduler)Sys.Scheduler).Advance(time);
    }

    protected void Advance(int milliseconds) => Advance(TimeSpan.FromMilliseconds(milliseconds));

    protected void NoMessage(TimeSpan? within = null) => ExpectNoMsg(within ?? TimeSpan.FromMilliseconds(100));
}

internal sealed class ManualClock
{
    private long _ticks;

    public TimeSpan Now => TimeSpan.FromTicks(Interlocked.Read(ref _ticks));

    public TimeSpan Read() => Now;

    public void Advance(TimeSpan time) => Interlocked.Add(ref _ticks, time.Ticks);
}

/// <summary>A transport that records everything an actor asks of it.</summary>
internal sealed class RecordingWire : IPeerWire
{
    private readonly object _gate = new();
    private readonly List<Handshake> _handshakes = [];
    private readonly List<WireMessage> _messages = [];

    public bool Started { get; private set; }
    public bool Closed { get; private set; }
    public int Acknowledged { get; private set; }

    /// <summary>When true, every send is refused, as if the outbox were full.</summary>
    public bool RefuseSends { get; set; }

    public IReadOnlyList<Handshake> Handshakes { get { lock (_gate) return [.. _handshakes]; } }
    public IReadOnlyList<WireMessage> Messages { get { lock (_gate) return [.. _messages]; } }

    public void Start() => Started = true;
    public void Close() => Closed = true;
    public void Acknowledge() => Acknowledged++;

    public bool TrySendHandshake(in Handshake handshake)
    {
        if (RefuseSends)
            return false;

        lock (_gate)
            _handshakes.Add(handshake);

        return true;
    }

    public bool TrySend(in WireMessage message)
    {
        if (RefuseSends)
            return false;

        lock (_gate)
            _messages.Add(message);

        return true;
    }
}

/// <summary>Stands in for a peer actor: hands everything it receives to a probe so a test can inspect it.</summary>
internal sealed class ForwardActor : ReceiveActor
{
    public ForwardActor(IActorRef target) => ReceiveAny(message => target.Tell(message, Sender));
}

/// <summary>
/// A tracker client whose answers the test controls: each announce stays pending until <see cref="Respond"/>.
/// </summary>
internal sealed class ScriptedTrackerClient : ITrackerClient
{
    private readonly object _gate = new();
    private readonly List<AnnounceRequest> _calls = [];
    private readonly Queue<TaskCompletionSource<AnnounceResponse>> _pending = new();

    public IReadOnlyList<AnnounceRequest> Calls { get { lock (_gate) return [.. _calls]; } }

    public ValueTask<AnnounceResponse> AnnounceAsync(AnnounceRequest request, CancellationToken cancellationToken = default)
    {
        var pending = new TaskCompletionSource<AnnounceResponse>();

        lock (_gate)
        {
            _calls.Add(request);
            _pending.Enqueue(pending);
        }

        return new ValueTask<AnnounceResponse>(pending.Task);
    }

    /// <summary>Answers the oldest unanswered announce.</summary>
    public void Respond(AnnounceResponse response)
    {
        TaskCompletionSource<AnnounceResponse> pending;
        lock (_gate)
            pending = _pending.Dequeue();

        pending.SetResult(response);
    }

    public void Succeed(int intervalSeconds = 0, int minSeconds = 0, params System.Net.IPEndPoint[] peers) =>
        Respond(new AnnounceResponse(true, null, TimeSpan.FromSeconds(intervalSeconds), TimeSpan.FromSeconds(minSeconds), peers));

    public void Fail(string error = "tracker down") => Respond(AnnounceResponse.Failure(error));
}

using System;
using System.IO.Pipelines;
using System.Threading.Tasks;
using Akka.Actor;
using Arivi.MetaInfo;
using Arivi.Peers;
using Arivi.Storage;
using Arivi.Trackers;

namespace Arivi.Torrents;

/// <summary>
/// The simple front door to one torrent: a thin facade over the actors (<see cref="TorrentFsm"/> and its children).
/// Safe to use from any thread; failures never escape as exceptions but show up in <see cref="State"/>,
/// <see cref="Error"/> and <see cref="Finished"/>.
/// </summary>
public sealed class TorrentSession : IAsyncDisposable
{
    private readonly ActorSystem _system;
    private readonly bool _ownsSystem;
    private readonly IActorRef _actor;
    private readonly SessionStatus _status = new();
    private int _disposed;

    /// <param name="tracker">Null for no tracker (peers then come only from <see cref="AddPeer"/>).</param>
    /// <param name="connector">Null to never dial out.</param>
    /// <param name="system">The actor system to run in. If null, the session creates and owns one.</param>
    /// <param name="resumeStore">Where verified-piece records are kept so restarts skip re-hashing; null to always re-hash.</param>
    public TorrentSession(
        Torrent torrent,
        IPieceStore store,
        ITrackerClient tracker = null,
        IPeerConnector connector = null,
        SessionOptions options = null,
        ActorSystem system = null,
        IResumeStore resumeStore = null)
    {
        options ??= new SessionOptions();
        _ownsSystem = system is null;
        _system = system ?? ActorSystem.Create("arivi-" + Guid.NewGuid().ToString("N")[..8]);

        IScheduler scheduler = _system.Scheduler;
        Func<TimeSpan> clock = () => scheduler.MonotonicClock;
        SessionStatus status = _status;

        _actor = _system.ActorOf(
            Props.Create(() => new TorrentFsm(torrent, store, tracker, connector, options, status, clock, resumeStore)),
            "torrent-" + Guid.NewGuid().ToString("N")[..8]);
    }

    public TorrentState State => _status.State;
    public int PeerCount => _status.PeerCount;
    public long Downloaded => _status.Downloaded;
    public long Uploaded => _status.Uploaded;
    public string Error => _status.Error;

    /// <summary>
    /// Completes with <see cref="TorrentState.Seeding"/> once every piece is present, or with
    /// <see cref="TorrentState.Error"/> or <see cref="TorrentState.Stopped"/> if it ends first.
    /// </summary>
    public Task<TorrentState> Finished => _status.Finished;

    /// <summary>Starts the torrent: checks existing data, announces to trackers, and begins transferring.</summary>
    public void Start() => _actor.Tell(new StartRequested());

    /// <summary>
    /// Hands over an established connection (an accepted one, or one dialled elsewhere). Peers added before the torrent is
    /// running wait until it is. Returns false if the session is shut down.
    /// </summary>
    public bool AddPeer(IDuplexPipe pipe, bool isInitiator)
    {
        if (_disposed != 0)
            return false;

        _actor.Tell(new AddPeer(pipe, isInitiator));
        return true;
    }

    /// <summary>
    /// Disconnects everyone, tells the trackers we are leaving, and (if there is a resume store) waits for the final resume
    /// record to be written. Call this before disposing for a clean, fast restart. The session stays usable for <see cref="Start"/>.
    /// </summary>
    public async Task StopAsync()
    {
        try
        {
            await _actor.Ask<Akka.Done>(new StopRequested(), TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // already shut down (or unresponsive): there is nothing more to stop
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            await _actor.GracefulStop(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            if (_ownsSystem)
                await _system.Terminate().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // shutting down anyway
        }
    }
}

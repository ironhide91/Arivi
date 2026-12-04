using System.Threading;
using System.Threading.Tasks;

namespace Arivi.Torrents;

/// <summary>
/// A thread-safe, read-only window onto a running torrent for code outside the actor system (UI, tests, the
/// <see cref="TorrentSession"/> facade). The torrent actor is the only writer.
/// </summary>
public sealed class SessionStatus
{
    private int _state;
    private int _peerCount;
    private long _downloaded;
    private long _uploaded;
    private string _error;

    internal TaskCompletionSource<TorrentState> FinishedSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TorrentState State => (TorrentState)Volatile.Read(ref _state);
    public int PeerCount => Volatile.Read(ref _peerCount);
    public long Downloaded => Interlocked.Read(ref _downloaded);
    public long Uploaded => Interlocked.Read(ref _uploaded);
    public string Error => Volatile.Read(ref _error);

    /// <summary>Completes with Seeding once every piece is present, or with Error or Stopped if it ends first.</summary>
    public Task<TorrentState> Finished => FinishedSource.Task;

    internal void Update(TorrentState state, int peerCount, long downloaded, long uploaded, string error)
    {
        Volatile.Write(ref _state, (int)state);
        Volatile.Write(ref _peerCount, peerCount);
        Interlocked.Exchange(ref _downloaded, downloaded);
        Interlocked.Exchange(ref _uploaded, uploaded);
        Volatile.Write(ref _error, error);
    }
}

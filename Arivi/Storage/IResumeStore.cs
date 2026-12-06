using System.Threading;
using System.Threading.Tasks;
using Arivi.MetaInfo;
using Arivi.Wire;

namespace Arivi.Storage;

/// <summary>
/// Remembers which pieces of a torrent are already verified, so a restart does not have to hash everything again.
/// Implementations must not throw. A resume record is only a hint: callers still spot-check it before trusting it.
/// </summary>
public interface IResumeStore
{
    /// <summary>
    /// The saved set of verified pieces, or null if there is none, it is damaged, it is for a different torrent, or its
    /// <paramref name="fingerprint"/> no longer matches the stored content (the files changed since it was saved).
    /// </summary>
    ValueTask<Bitfield> LoadAsync(Torrent torrent, string fingerprint, CancellationToken cancellationToken = default);

    /// <summary>
    /// Saves the set of verified pieces together with the content fingerprint taken after those pieces were flushed to
    /// disk. Replaces any earlier record atomically: a crash mid-save leaves the previous record intact.
    /// </summary>
    ValueTask<IoResult> SaveAsync(Torrent torrent, Bitfield have, string fingerprint, CancellationToken cancellationToken = default);

    /// <summary>Forgets the record for this torrent (for example when the torrent is removed).</summary>
    ValueTask<IoResult> DeleteAsync(Torrent torrent, CancellationToken cancellationToken = default);
}

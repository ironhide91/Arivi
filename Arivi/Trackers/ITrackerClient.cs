using System.Threading;
using System.Threading.Tasks;

namespace Arivi.Trackers;

/// <summary>Sends one announce to one tracker. Must not throw: failures come back as <see cref="AnnounceResponse.Failure"/>.</summary>
public interface ITrackerClient
{
    ValueTask<AnnounceResponse> AnnounceAsync(AnnounceRequest request, CancellationToken cancellationToken = default);
}

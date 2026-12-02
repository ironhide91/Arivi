using System;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Arivi.Peers;
using Arivi.Storage;
using Arivi.Trackers;

namespace Arivi.Tests.Support;

internal sealed class FakeTrackerClient(params IPEndPoint[] peers) : ITrackerClient
{
    private readonly List<AnnounceEvent> _events = [];

    public IReadOnlyList<AnnounceEvent> Events
    {
        get { lock (_events) return [.. _events]; }
    }

    public ValueTask<AnnounceResponse> AnnounceAsync(AnnounceRequest request, CancellationToken cancellationToken = default)
    {
        lock (_events)
            _events.Add(request.Event);

        return new ValueTask<AnnounceResponse>(
            new AnnounceResponse(true, null, TimeSpan.FromMinutes(30), TimeSpan.Zero, peers));
    }
}

/// <summary>Hands out in-memory connections, giving the far end to a callback (usually a scripted peer).</summary>
internal sealed class FakeConnector(Action<IPEndPoint, IDuplexPipe> onConnect) : IPeerConnector
{
    public int Attempts;

    public ValueTask<IDuplexPipe> ConnectAsync(IPEndPoint endpoint, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Attempts);
        (IDuplexPipe local, IDuplexPipe remote) = DuplexPipe.CreatePair();
        onConnect(endpoint, remote);
        return new ValueTask<IDuplexPipe>(local);
    }
}

/// <summary>Wraps a store and fails every write after the first <paramref name="allowedWrites"/>.</summary>
internal sealed class FailingStore(IPieceStore inner, int allowedWrites) : IPieceStore
{
    private int _writes;

    public bool IsNew => inner.IsNew;

    public ValueTask<IoResult> WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) =>
        Interlocked.Increment(ref _writes) > allowedWrites
            ? new ValueTask<IoResult>(IoResult.Fail("disk is full"))
            : inner.WriteAsync(offset, data, cancellationToken);

    public ValueTask<IoResult> ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default) =>
        inner.ReadAsync(offset, destination, cancellationToken);
}

internal sealed class TempDirectory : IDisposable
{
    public TempDirectory() => Path = System.IO.Directory.CreateTempSubdirectory("arivi-test-").FullName;

    public string Path { get; }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(Path, recursive: true); }
        catch (System.IO.IOException) { /* best effort */ }
    }
}

internal static class Wait
{
    /// <summary>Polls until <paramref name="condition"/> holds; fails the test with a clear message on timeout.</summary>
    public static async Task UntilAsync(Func<bool> condition, string what, int timeoutMs = 10_000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Timed out waiting for: " + what);

            await Task.Delay(10);
        }
    }

    public static async Task<T> ForAsync<T>(Task<T> task, string what, int timeoutMs = 10_000)
    {
        try
        {
            return await task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("Timed out waiting for: " + what);
        }
    }
}

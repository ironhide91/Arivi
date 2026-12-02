using System.IO;
using System.IO.Pipelines;

namespace Arivi.Peers;

/// <summary>Helpers for the transport abstraction: a peer connection only needs an <see cref="IDuplexPipe"/>.</summary>
public static class DuplexPipe
{
    /// <summary>Wraps a stream (for example a NetworkStream); completing the pipe closes the stream.</summary>
    public static IDuplexPipe FromStream(Stream stream) => new Pair(PipeReader.Create(stream), PipeWriter.Create(stream));

    /// <summary>Two connected in-memory ends: whatever one writes, the other reads. Useful for tests and loopback.</summary>
    public static (IDuplexPipe First, IDuplexPipe Second) CreatePair()
    {
        var toSecond = new Pipe();
        var toFirst = new Pipe();
        return (new Pair(toFirst.Reader, toSecond.Writer), new Pair(toSecond.Reader, toFirst.Writer));
    }

    private sealed class Pair(PipeReader input, PipeWriter output) : IDuplexPipe
    {
        public PipeReader Input { get; } = input;
        public PipeWriter Output { get; } = output;
    }
}

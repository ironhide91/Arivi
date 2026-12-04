using System;
using System.Buffers;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Arivi.Wire;

namespace Arivi.Peers;

/// <summary>
/// The I/O side of one peer: where pipes and channels meet the state machines. It owns no protocol rules.
/// <list type="bullet">
/// <item>Read loop: PipeReader → <see cref="WireCodec"/> → <see cref="PeerInput"/> events pushed to the sink. Only
/// <c>inboundWindow</c> items may be unacknowledged at once (see <see cref="Acknowledge"/>); beyond that the loop stops
/// reading, the pipe fills, and TCP flow control slows the sender. This is what keeps a fast peer from growing an
/// actor mailbox without limit.</item>
/// <item>Write loop: a bounded outbox channel → codec → PipeWriter. Messages queued together are flushed together.</item>
/// <item>Any failure or end of either loop becomes a single <see cref="ConnectionClosed"/> event.</item>
/// </list>
/// The loops never throw: exceptions from the transport are converted to a close reason at this edge.
/// </summary>
public sealed class PeerConnection : IPeerWire
{
    private readonly record struct Outbound(bool IsHandshake, Handshake Handshake, WireMessage Message);

    private readonly IDuplexPipe _pipe;
    private readonly Func<PeerInput, ValueTask> _sink;
    private readonly int _maxMessageLength;
    private readonly Channel<Outbound> _outbox;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _credits;

    private Task _run = Task.CompletedTask;

    /// <param name="sink">Receives every event from the peer, in order.</param>
    /// <param name="inboundWindow">How many received handshakes/messages may be delivered but not yet acknowledged.</param>
    public PeerConnection(
        IDuplexPipe pipe,
        Func<PeerInput, ValueTask> sink,
        int outboxCapacity = 256,
        int maxMessageLength = WireCodec.DefaultMaxMessageLength,
        int inboundWindow = 64)
    {
        _pipe = pipe;
        _sink = sink;
        _maxMessageLength = maxMessageLength;
        _credits = new SemaphoreSlim(Math.Max(1, inboundWindow), Math.Max(1, inboundWindow));
        _outbox = Channel.CreateBounded<Outbound>(new BoundedChannelOptions(outboxCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    /// <summary>Completes when both loops have ended and the closed event has been delivered.</summary>
    public Task Completion => _run;

    /// <summary>Queues our handshake. False if the outbox is full or the connection is closed.</summary>
    public bool TrySendHandshake(in Handshake handshake) => _outbox.Writer.TryWrite(new Outbound(true, handshake, default));

    /// <summary>Queues a message without blocking. False if the outbox is full (a peer that cannot keep up) or closed.</summary>
    public bool TrySend(in WireMessage message) => _outbox.Writer.TryWrite(new Outbound(false, default, message));

    public void Start() => _run = RunAsync();

    /// <summary>Returns one unit of the inbound window, letting the read loop deliver another item.</summary>
    public void Acknowledge()
    {
        try
        {
            _credits.Release();
        }
        catch (SemaphoreFullException)
        {
            // more acknowledgements than deliveries; the window is already full, nothing to do
        }
    }

    /// <summary>Stops both loops and closes the pipe. Safe to call more than once.</summary>
    public void Close()
    {
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { /* already finished */ }

        _outbox.Writer.TryComplete();
    }

    private async Task RunAsync()
    {
        Task<string> read = ReadLoopAsync(_cts.Token);
        Task<string> write = WriteLoopAsync(_cts.Token);

        // When either side ends, the other has nothing left to do.
        Task<string> first = await Task.WhenAny(read, write).ConfigureAwait(false);
        string reason = first.Result;      // the loops never throw, so this is already complete
        Close();
        await Task.WhenAll(read, write).ConfigureAwait(false);

        try
        {
            await _pipe.Input.CompleteAsync().ConfigureAwait(false);
            await _pipe.Output.CompleteAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Completing a half-dead transport can throw; the connection is finished either way.
        }

        await _sink(new ConnectionClosed(reason)).ConfigureAwait(false);
        _cts.Dispose();
    }

    private async Task<string> ReadLoopAsync(CancellationToken cancellationToken)
    {
        PipeReader reader = _pipe.Input;
        bool handshakeDone = false;

        try
        {
            while (true)
            {
                ReadResult result = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = result.Buffer;

                while (true)
                {
                    DecodeStatus status;
                    string error;

                    if (!handshakeDone)
                    {
                        status = WireCodec.TryDecodeHandshake(ref buffer, out Handshake handshake, out error);
                        if (status == DecodeStatus.Decoded)
                        {
                            handshakeDone = true;
                            await _credits.WaitAsync(cancellationToken).ConfigureAwait(false);
                            await _sink(new HandshakeReceived(handshake)).ConfigureAwait(false);
                            continue;
                        }
                    }
                    else
                    {
                        status = WireCodec.TryDecode(ref buffer, out WireMessage message, out error, _maxMessageLength);
                        if (status == DecodeStatus.Decoded)
                        {
                            await _credits.WaitAsync(cancellationToken).ConfigureAwait(false);
                            await _sink(new MessageReceived(message)).ConfigureAwait(false);
                            continue;
                        }
                    }

                    if (status == DecodeStatus.Error)
                    {
                        reader.AdvanceTo(buffer.Start, buffer.End);
                        return "Protocol error: " + error;
                    }

                    break;   // need more data
                }

                reader.AdvanceTo(buffer.Start, buffer.End);

                if (result.IsCompleted)
                    return buffer.IsEmpty ? "Remote closed the connection" : "Connection closed in the middle of a message";
            }
        }
        catch (OperationCanceledException)
        {
            return "Closed locally";
        }
        catch (Exception ex)
        {
            // Sockets and streams can throw many types; every one of them means "this connection is gone".
            return "Read failed: " + ex.Message;
        }
    }

    private async Task<string> WriteLoopAsync(CancellationToken cancellationToken)
    {
        PipeWriter writer = _pipe.Output;
        ChannelReader<Outbound> outbox = _outbox.Reader;

        try
        {
            while (await outbox.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                // Drain everything queued, then flush once.
                while (outbox.TryRead(out Outbound item))
                {
                    if (!Write(writer, item))
                        return "Failed to encode an outgoing message";
                }

                FlushResult flush = await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
                if (flush.IsCompleted)
                    return "Remote stopped reading";
            }

            return "Closed locally";
        }
        catch (OperationCanceledException)
        {
            return "Closed locally";
        }
        catch (Exception ex)
        {
            return "Write failed: " + ex.Message;
        }
    }

    private static bool Write(PipeWriter writer, in Outbound item)
    {
        if (!item.IsHandshake)
            return WireCodec.TryWrite(writer, item.Message);

        if (!WireCodec.TryEncodeHandshake(item.Handshake, writer.GetSpan(Handshake.Length), out int written))
            return false;

        writer.Advance(written);
        return true;
    }
}

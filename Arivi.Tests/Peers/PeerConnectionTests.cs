using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Arivi.MetaInfo;
using Arivi.Peers;
using Arivi.Tests.Support;
using Arivi.Wire;
using Xunit;

namespace Arivi.Tests.Peers;

public class PeerConnectionTests
{
    private static readonly Torrent Torrent = TestTorrents.Single(TestTorrents.Content(5000), 1024);

    private sealed class Harness
    {
        private readonly Channel<PeerInput> _events = Channel.CreateUnbounded<PeerInput>();

        public Harness(int outboxCapacity = 256, int inboundWindow = 64)
        {
            (IDuplexPipe local, IDuplexPipe remote) = DuplexPipe.CreatePair();
            Remote = new WireStream(remote);
            RemotePipe = remote;
            Connection = new PeerConnection(local, input =>
            {
                _events.Writer.TryWrite(input);
                return ValueTask.CompletedTask;
            }, outboxCapacity, inboundWindow: inboundWindow);
        }

        public PeerConnection Connection { get; }
        public WireStream Remote { get; }
        public IDuplexPipe RemotePipe { get; }
        public int Delivered => _events.Reader.Count;

        public async Task<PeerInput> NextEventAsync() =>
            await Wait.ForAsync(_events.Reader.ReadAsync().AsTask(), "a connection event");
    }

    private static Handshake RemoteHandshake() => new(0, Torrent.InfoHash, FakePeers.PeerId('R'));

    [Fact]
    public async Task DeliversTheHandshakeAndMessagesInOrderThenReportsTheClose()
    {
        var harness = new Harness();
        harness.Connection.Start();

        await harness.Remote.SendHandshakeAsync(RemoteHandshake(), default);
        await harness.Remote.SendAsync(WireMessage.Unchoke, default);
        await harness.Remote.SendAsync(WireMessage.Have(3), default);
        harness.Remote.Close();

        Assert.IsType<HandshakeReceived>(await harness.NextEventAsync());
        Assert.Equal(MessageKind.Unchoke, Assert.IsType<MessageReceived>(await harness.NextEventAsync()).Message.Kind);
        Assert.Equal(3, Assert.IsType<MessageReceived>(await harness.NextEventAsync()).Message.Index);

        var closed = Assert.IsType<ConnectionClosed>(await harness.NextEventAsync());
        Assert.Contains("Remote closed", closed.Reason);
        await Wait.ForAsync(harness.Connection.Completion.ContinueWith(_ => true), "the connection to finish");
    }

    [Fact]
    public async Task SendsWhatItIsGiven()
    {
        var harness = new Harness();
        harness.Connection.Start();

        Assert.True(harness.Connection.TrySendHandshake(new Handshake(0, Torrent.InfoHash, FakePeers.PeerId('M'))));
        Assert.True(harness.Connection.TrySend(WireMessage.Interested));
        Assert.True(harness.Connection.TrySend(WireMessage.Request(1, 0, 1024)));

        Handshake handshake = (await Wait.ForAsync(harness.Remote.ReadHandshakeAsync(default), "handshake")).Value;
        Assert.True(handshake.InfoHash == Torrent.InfoHash);
        Assert.Equal(MessageKind.Interested, (await Wait.ForAsync(harness.Remote.ReadMessageAsync(default), "interested")).Value.Kind);
        Assert.Equal(1, (await Wait.ForAsync(harness.Remote.ReadMessageAsync(default), "request")).Value.Index);

        harness.Connection.Close();
    }

    [Fact]
    public async Task ReassemblesMessagesDeliveredOneByteAtATime()
    {
        var harness = new Harness();
        harness.Connection.Start();

        var bytes = new List<byte>();
        byte[] handshake = new byte[Handshake.Length];
        WireCodec.TryEncodeHandshake(RemoteHandshake(), handshake, out _);
        bytes.AddRange(handshake);
        byte[] message = new byte[WireCodec.GetEncodedLength(WireMessage.Request(2, 100, 200))];
        WireCodec.TryEncode(WireMessage.Request(2, 100, 200), message, out _);
        bytes.AddRange(message);

        foreach (byte b in bytes)
        {
            harness.RemotePipe.Output.GetSpan(1)[0] = b;
            harness.RemotePipe.Output.Advance(1);
            await harness.RemotePipe.Output.FlushAsync();
        }

        Assert.IsType<HandshakeReceived>(await harness.NextEventAsync());
        var request = Assert.IsType<MessageReceived>(await harness.NextEventAsync()).Message;
        Assert.Equal((MessageKind.Request, 2, 100, 200), (request.Kind, request.Index, request.Begin, request.Length));

        harness.Connection.Close();
    }

    [Fact]
    public async Task ProtocolViolationsCloseTheConnection()
    {
        var harness = new Harness();
        harness.Connection.Start();

        await harness.Remote.SendHandshakeAsync(RemoteHandshake(), default);
        Assert.IsType<HandshakeReceived>(await harness.NextEventAsync());

        harness.RemotePipe.Output.Write(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 1 });    // a 4 GiB message
        await harness.RemotePipe.Output.FlushAsync();

        var closed = Assert.IsType<ConnectionClosed>(await harness.NextEventAsync());
        Assert.Contains("Protocol error", closed.Reason);
    }

    [Fact]
    public async Task GarbageInsteadOfAHandshakeClosesTheConnection()
    {
        var harness = new Harness();
        harness.Connection.Start();

        harness.RemotePipe.Output.Write(new byte[] { 0x47, 0x45, 0x54, 0x20 });         // "GET "
        await harness.RemotePipe.Output.FlushAsync();

        Assert.Contains("Protocol error", Assert.IsType<ConnectionClosed>(await harness.NextEventAsync()).Reason);
    }

    [Fact]
    public async Task ClosingLocallyReportsExactlyOneCloseAndStopsSending()
    {
        var harness = new Harness();
        harness.Connection.Start();

        harness.Connection.Close();
        harness.Connection.Close();

        Assert.IsType<ConnectionClosed>(await harness.NextEventAsync());
        await Wait.ForAsync(harness.Connection.Completion.ContinueWith(_ => true), "the connection to finish");
        Assert.False(harness.Connection.TrySend(WireMessage.Choke));
    }

    [Fact]
    public void RefusesMessagesInsteadOfBufferingWithoutLimitWhenTheOutboxIsFull()
    {
        var harness = new Harness(outboxCapacity: 2);   // never started, so nothing drains the outbox

        Assert.True(harness.Connection.TrySend(WireMessage.Choke));
        Assert.True(harness.Connection.TrySend(WireMessage.Unchoke));
        Assert.False(harness.Connection.TrySend(WireMessage.Interested));
    }

    [Fact]
    public async Task ReadingStopsOnceTheInboundWindowIsFullUntilItemsAreAcknowledged()
    {
        var harness = new Harness(inboundWindow: 3);
        harness.Connection.Start();

        await harness.Remote.SendHandshakeAsync(RemoteHandshake(), default);      // uses the first of 3 credits

        // Keep sending until the pipe pushes back. Without backpressure this loop would never block.
        Task<bool> sender = Task.Run(async () =>
        {
            for (int i = 0; i < 20_000; i++)
            {
                WireCodec.TryWrite(harness.RemotePipe.Output, WireMessage.Have(i % 5));
                FlushResult flush = await harness.RemotePipe.Output.FlushAsync();
                if (flush.IsCompleted)
                    return false;
            }

            return true;
        });

        await Task.Delay(500);
        Assert.False(sender.IsCompleted);          // held back: nobody acknowledged anything
        Assert.Equal(3, harness.Delivered);        // exactly the window: the handshake plus two messages

        // A consumer that keeps up acknowledges as it goes, and everything flows.
        using var cts = new CancellationTokenSource();
        Task acknowledger = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                for (int i = 0; i < 20; i++)
                    harness.Connection.Acknowledge();

                await Task.Delay(1);
            }
        });

        Assert.True(await Wait.ForAsync(sender, "the sender to finish once the consumer caught up", 60_000));
        cts.Cancel();
        await acknowledger;
        harness.Connection.Close();
    }
}

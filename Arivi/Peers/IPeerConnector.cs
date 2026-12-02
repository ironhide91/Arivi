using System;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Arivi.Peers;

/// <summary>Opens an outgoing connection. Returns null on failure; must not throw.</summary>
public interface IPeerConnector
{
    ValueTask<IDuplexPipe> ConnectAsync(IPEndPoint endpoint, CancellationToken cancellationToken = default);
}

public sealed class TcpPeerConnector(TimeSpan? connectTimeout = null) : IPeerConnector
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    public async ValueTask<IDuplexPipe> ConnectAsync(IPEndPoint endpoint, CancellationToken cancellationToken = default)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(connectTimeout ?? DefaultTimeout);

            await socket.ConnectAsync(endpoint, cts.Token).ConfigureAwait(false);
            return DuplexPipe.FromStream(new NetworkStream(socket, ownsSocket: true));
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            socket.Dispose();
            return null;
        }
    }
}

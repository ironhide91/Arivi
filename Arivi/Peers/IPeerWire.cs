using Arivi.Wire;

namespace Arivi.Peers;

/// <summary>
/// The transport as a peer actor sees it: queue things to send, close it, and acknowledge what it received.
/// <see cref="PeerConnection"/> is the real implementation; tests use a recording fake.
/// All members are safe to call from the actor thread and must not throw.
/// </summary>
public interface IPeerWire
{
    /// <summary>Starts reading and writing.</summary>
    void Start();

    /// <summary>Queues our handshake. False if the outbox is full or the transport is closed.</summary>
    bool TrySendHandshake(in Handshake handshake);

    /// <summary>Queues a message without blocking. False if the outbox is full (a peer that cannot keep up) or closed.</summary>
    bool TrySend(in WireMessage message);

    /// <summary>
    /// The actor has finished with one received handshake or message. The connection only delivers a limited number of
    /// unacknowledged items, so this is what lets the next one through (backpressure into TCP).
    /// </summary>
    void Acknowledge();

    /// <summary>Stops the transport. Safe to call more than once.</summary>
    void Close();
}

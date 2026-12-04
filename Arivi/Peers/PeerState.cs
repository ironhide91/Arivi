namespace Arivi.Peers;

/// <summary>
/// The phases of one peer connection. A connection that ends does not get a state: the actor stops
/// and reports <see cref="Closed"/> to its owner.
/// </summary>
public enum PeerPhase
{
    /// <summary>Created; the transport is not confirmed up yet.</summary>
    Connecting,

    /// <summary>Waiting for (and possibly sending) the handshake.</summary>
    Handshaking,

    /// <summary>Handshake done; wire messages flow.</summary>
    Active,
}

/// <summary>
/// What a peer FSM carries between messages. Only values that change decisions live here; per-connection
/// bookkeeping (outstanding requests, timestamps, the peer's pieces) stays in the actor, which owns it exclusively.
/// </summary>
public sealed record PeerData
{
    // BEP 3: connections start choked and not interested, in both directions.
    public bool AmChoking { get; init; } = true;
    public bool AmInterested { get; init; }
    public bool PeerChoking { get; init; } = true;
    public bool PeerInterested { get; init; }

    /// <summary>True once any message has arrived after the handshake (a Bitfield is only valid as the first).</summary>
    public bool MessageSeen { get; init; }

    /// <summary>Why the connection is being closed; set just before the actor stops.</summary>
    public string CloseReason { get; init; }
}

/// <param name="HandshakeMs">Time allowed for the handshake to complete.</param>
/// <param name="InactivityMs">Drop a peer that sent nothing (not even a keep-alive) for this long.</param>
/// <param name="KeepAliveMs">Send a keep-alive after this long without sending anything.</param>
/// <param name="RequestMs">A requested block not answered within this long is given back to the picker.</param>
/// <param name="SweepMs">How often inactivity, request expiry and keep-alives are evaluated.</param>
public sealed record PeerTimeouts(
    int HandshakeMs = 10_000,
    int InactivityMs = 120_000,
    int KeepAliveMs = 90_000,
    int RequestMs = 30_000,
    int SweepMs = 1_000);

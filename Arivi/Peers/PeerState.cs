namespace Arivi.Peers;

public enum PeerPhase
{
    /// <summary>Created; the socket is not up yet.</summary>
    Connecting,

    /// <summary>Waiting for (and possibly sending) the handshake.</summary>
    Handshaking,

    /// <summary>Handshake done; wire messages flow.</summary>
    Active,

    /// <summary>Finished. Terminal: all further input is ignored.</summary>
    Closed,
}

/// <param name="HandshakeMs">Time allowed from creation until the handshake completes.</param>
/// <param name="InactivityMs">Drop a peer that sent nothing (not even a keep-alive) for this long.</param>
/// <param name="KeepAliveMs">Send a keep-alive after this long without sending anything.</param>
/// <param name="RequestMs">A requested block not answered within this long is given back to the picker.</param>
public sealed record PeerTimeouts(
    int HandshakeMs = 10_000,
    int InactivityMs = 120_000,
    int KeepAliveMs = 90_000,
    int RequestMs = 30_000);

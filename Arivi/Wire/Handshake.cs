using System;
using Arivi.MetaInfo;

namespace Arivi.Wire;

/// <summary>
/// The fixed 68-byte message both sides send first: protocol name, 8 reserved feature bits,
/// the torrent's info-hash, and the sender's peer id.
/// </summary>
/// <param name="Reserved">The 8 reserved bytes as a big-endian integer (byte 0 is the most significant).</param>
/// <param name="InfoHash">Which torrent the sender wants to talk about.</param>
/// <param name="PeerId">The sender's 20-byte id.</param>
public readonly record struct Handshake(ulong Reserved, InfoHash InfoHash, ReadOnlyMemory<byte> PeerId)
{
    public const int Length = 68;
    public const int PeerIdLength = 20;

    /// <summary>Reserved byte 5, bit 0x10: BEP 10 extension protocol.</summary>
    public const ulong ExtensionProtocolBit = 0x0000_0000_0010_0000UL;

    /// <summary>Reserved byte 7, bit 0x04: BEP 6 fast extension.</summary>
    public const ulong FastExtensionBit = 0x0000_0000_0000_0004UL;

    /// <summary>Reserved byte 7, bit 0x01: BEP 5 DHT.</summary>
    public const ulong DhtBit = 0x0000_0000_0000_0001UL;

    public bool SupportsExtensionProtocol => (Reserved & ExtensionProtocolBit) != 0;
    public bool SupportsFastExtension => (Reserved & FastExtensionBit) != 0;
    public bool SupportsDht => (Reserved & DhtBit) != 0;
}

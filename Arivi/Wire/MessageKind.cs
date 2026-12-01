namespace Arivi.Wire;

/// <summary>
/// Peer-wire message types. Values 0-9 are the message ids on the wire (BEP 3, plus Port from BEP 5).
/// <see cref="Unknown"/> and <see cref="KeepAlive"/> are not wire ids: a keep-alive is a zero-length
/// message with no id, and any id not listed here decodes as Unknown so extensions can be ignored safely.
/// </summary>
public enum MessageKind : byte
{
    Choke = 0,
    Unchoke = 1,
    Interested = 2,
    NotInterested = 3,
    Have = 4,
    Bitfield = 5,
    Request = 6,
    Piece = 7,
    Cancel = 8,
    Port = 9,

    Unknown = 254,
    KeepAlive = 255,
}

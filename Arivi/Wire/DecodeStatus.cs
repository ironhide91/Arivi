namespace Arivi.Wire;

/// <summary>Result of trying to decode one item from a partially received byte stream.</summary>
public enum DecodeStatus
{
    /// <summary>An item was decoded and consumed from the buffer.</summary>
    Decoded,

    /// <summary>The buffer holds only part of an item; nothing was consumed. Read more bytes and retry.</summary>
    NeedMoreData,

    /// <summary>The bytes are not valid protocol. The connection should be dropped.</summary>
    Error,
}

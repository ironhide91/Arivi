/// A fault in the byte stream itself. After one of these the connection cannot be resynchronised.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
#[non_exhaustive]
pub enum WireError {
    /// The peer announced a message longer than we accept.
    #[error("message of {len} bytes exceeds the limit of {max}")]
    TooLarge {
        /// The announced length.
        len: u32,
        /// Our limit.
        max: u32,
    },
    /// A known message with the wrong size.
    #[error("message {id} has invalid length {len}")]
    BadLength {
        /// The message id.
        id: u8,
        /// The announced length, including the id byte.
        len: u32,
    },
    /// The first bytes are not a BitTorrent handshake.
    #[error("not a BitTorrent handshake")]
    BadHandshake,
}

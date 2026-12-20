//! The messages exchanged after the handshake.

use arivi_core::{BlockRequest, PieceIndex};
use bytes::Bytes;

/// Message ids on the wire.
pub mod id {
    /// `choke`
    pub const CHOKE: u8 = 0;
    /// `unchoke`
    pub const UNCHOKE: u8 = 1;
    /// `interested`
    pub const INTERESTED: u8 = 2;
    /// `not interested`
    pub const NOT_INTERESTED: u8 = 3;
    /// `have`
    pub const HAVE: u8 = 4;
    /// `bitfield`
    pub const BITFIELD: u8 = 5;
    /// `request`
    pub const REQUEST: u8 = 6;
    /// `piece`
    pub const PIECE: u8 = 7;
    /// `cancel`
    pub const CANCEL: u8 = 8;
    /// `port` (DHT, BEP 5)
    pub const PORT: u8 = 9;
    /// `suggest piece` (Fast Extension)
    pub const SUGGEST: u8 = 0x0d;
    /// `have all` (Fast Extension)
    pub const HAVE_ALL: u8 = 0x0e;
    /// `have none` (Fast Extension)
    pub const HAVE_NONE: u8 = 0x0f;
    /// `reject request` (Fast Extension)
    pub const REJECT_REQUEST: u8 = 0x10;
    /// `allowed fast` (Fast Extension)
    pub const ALLOWED_FAST: u8 = 0x11;
    /// Extension protocol envelope (BEP 10)
    pub const EXTENDED: u8 = 20;
}

/// One message. Payloads are [`Bytes`], slices of the network read buffer, so
/// decoding a 16 KiB block copies nothing.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Message {
    /// Zero-length message that keeps a connection alive.
    KeepAlive,
    /// The sender will not serve requests.
    Choke,
    /// The sender will serve requests.
    Unchoke,
    /// The sender wants pieces from the receiver.
    Interested,
    /// The sender wants nothing.
    NotInterested,
    /// The sender now has a piece.
    Have(PieceIndex),
    /// The sender's pieces, one bit each. Validated against the torrent later.
    Bitfield(Bytes),
    /// Asks for a block.
    Request(BlockRequest),
    /// A block of data.
    Piece {
        /// The piece it belongs to.
        piece: PieceIndex,
        /// Offset within the piece.
        begin: u32,
        /// The bytes.
        data: Bytes,
    },
    /// Withdraws a request.
    Cancel(BlockRequest),
    /// The sender's DHT port.
    Port(u16),
    /// Fast Extension: you might like this piece.
    Suggest(PieceIndex),
    /// Fast Extension: the sender has every piece.
    HaveAll,
    /// Fast Extension: the sender has no piece.
    HaveNone,
    /// Fast Extension: a request will not be served.
    RejectRequest(BlockRequest),
    /// Fast Extension: you may request this piece even while choked.
    AllowedFast(PieceIndex),
    /// Extension protocol message: sub-id and payload.
    Extended {
        /// The extension's id (0 is the extension handshake).
        id: u8,
        /// The payload.
        payload: Bytes,
    },
    /// A message id we do not know. Passed on so that new messages do not break the stream.
    Unknown {
        /// The id.
        id: u8,
        /// Everything after the id.
        payload: Bytes,
    },
}

impl Message {
    /// The wire id; `None` for a keep-alive.
    pub fn id(&self) -> Option<u8> {
        Some(match self {
            Self::KeepAlive => return None,
            Self::Choke => id::CHOKE,
            Self::Unchoke => id::UNCHOKE,
            Self::Interested => id::INTERESTED,
            Self::NotInterested => id::NOT_INTERESTED,
            Self::Have(_) => id::HAVE,
            Self::Bitfield(_) => id::BITFIELD,
            Self::Request(_) => id::REQUEST,
            Self::Piece { .. } => id::PIECE,
            Self::Cancel(_) => id::CANCEL,
            Self::Port(_) => id::PORT,
            Self::Suggest(_) => id::SUGGEST,
            Self::HaveAll => id::HAVE_ALL,
            Self::HaveNone => id::HAVE_NONE,
            Self::RejectRequest(_) => id::REJECT_REQUEST,
            Self::AllowedFast(_) => id::ALLOWED_FAST,
            Self::Extended { .. } => id::EXTENDED,
            Self::Unknown { id, .. } => *id,
        })
    }

    /// A short name for logs.
    pub fn name(&self) -> &'static str {
        match self {
            Self::KeepAlive => "keep-alive",
            Self::Choke => "choke",
            Self::Unchoke => "unchoke",
            Self::Interested => "interested",
            Self::NotInterested => "not-interested",
            Self::Have(_) => "have",
            Self::Bitfield(_) => "bitfield",
            Self::Request(_) => "request",
            Self::Piece { .. } => "piece",
            Self::Cancel(_) => "cancel",
            Self::Port(_) => "port",
            Self::Suggest(_) => "suggest",
            Self::HaveAll => "have-all",
            Self::HaveNone => "have-none",
            Self::RejectRequest(_) => "reject-request",
            Self::AllowedFast(_) => "allowed-fast",
            Self::Extended { .. } => "extended",
            Self::Unknown { .. } => "unknown",
        }
    }

    /// Whether the message exists only with the Fast Extension (BEP 6).
    pub fn is_fast_extension(&self) -> bool {
        matches!(
            self,
            Self::Suggest(_)
                | Self::HaveAll
                | Self::HaveNone
                | Self::RejectRequest(_)
                | Self::AllowedFast(_)
        )
    }

    /// Bytes after the 4-byte length prefix.
    pub(crate) fn body_len(&self) -> usize {
        match self {
            Self::KeepAlive => 0,
            Self::Choke
            | Self::Unchoke
            | Self::Interested
            | Self::NotInterested
            | Self::HaveAll
            | Self::HaveNone => 1,
            Self::Have(_) | Self::Suggest(_) | Self::AllowedFast(_) => 5,
            Self::Port(_) => 3,
            Self::Request(_) | Self::Cancel(_) | Self::RejectRequest(_) => 13,
            Self::Bitfield(bits) => 1 + bits.len(),
            Self::Piece { data, .. } => 9 + data.len(),
            Self::Extended { payload, .. } => 2 + payload.len(),
            Self::Unknown { payload, .. } => 1 + payload.len(),
        }
    }

    /// The size on the wire, length prefix included.
    pub fn encoded_len(&self) -> usize {
        4 + self.body_len()
    }
}

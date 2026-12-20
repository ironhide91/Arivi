//! The BitTorrent peer wire protocol (BEP 3, BEP 6, framing of BEP 10).

mod codec;
mod error;
mod fast;
mod handshake;
mod message;
mod peer_id;
mod session;

pub use codec::{Codec, DEFAULT_MAX_MESSAGE_LEN, piece_header};
pub use error::WireError;
pub use fast::allowed_fast_set;
pub use handshake::{
    HANDSHAKE_LEN, Handshake, HandshakePrefix, PREFIX_LEN, PROTOCOL, ReservedBits, decode_prefix,
};
pub use message::{Message, id};
pub use peer_id::PeerId;
pub use session::{Event, PeerSession, ProtocolError, Refusal, RequestError, SessionConfig};

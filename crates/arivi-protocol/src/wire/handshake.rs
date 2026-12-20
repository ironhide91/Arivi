//! The opening exchange of a connection (BEP 3).
//!
//! A handshake is `19`, `BitTorrent protocol`, 8 reserved bytes, the 20-byte info
//! hash and the 20-byte peer id: 68 bytes. A server needs the info hash to choose
//! which torrent the connection belongs to before it answers, so reading is
//! split in two: [`decode_prefix`] after 48 bytes, [`Handshake::decode`] after 68.

use super::error::WireError;
use super::peer_id::PeerId;

/// The protocol string.
pub const PROTOCOL: &[u8; 19] = b"BitTorrent protocol";
/// Bytes up to and including the info hash.
pub const PREFIX_LEN: usize = 48;
/// The whole handshake.
pub const HANDSHAKE_LEN: usize = 68;

/// The 8 reserved bytes, used to announce optional features.
#[derive(Clone, Copy, PartialEq, Eq, Default, Debug)]
pub struct ReservedBits([u8; 8]);

impl ReservedBits {
    /// Wraps the raw bytes.
    pub const fn from_bytes(bytes: [u8; 8]) -> Self {
        Self(bytes)
    }

    /// The raw bytes.
    pub const fn as_bytes(&self) -> &[u8; 8] {
        &self.0
    }

    /// What Arivi announces: extension protocol, DHT and Fast Extension.
    pub const fn arivi() -> Self {
        Self([0, 0, 0, 0, 0, 0x10, 0, 0x05])
    }

    /// Extension protocol, BEP 10 (byte 5, 0x10).
    pub const fn extension_protocol(&self) -> bool {
        self.0[5] & 0x10 != 0
    }

    /// DHT, BEP 5: the peer understands the `port` message (byte 7, 0x01).
    pub const fn dht(&self) -> bool {
        self.0[7] & 0x01 != 0
    }

    /// Fast Extension, BEP 6 (byte 7, 0x04).
    pub const fn fast(&self) -> bool {
        self.0[7] & 0x04 != 0
    }

    /// A hybrid torrent's v1 peer offering to upgrade to v2, BEP 52 (byte 7, 0x10).
    pub const fn v2_upgrade(&self) -> bool {
        self.0[7] & 0x10 != 0
    }

    /// Adds the v2 upgrade bit.
    pub const fn with_v2_upgrade(mut self) -> Self {
        self.0[7] |= 0x10;
        self
    }
}

/// The part of a handshake that identifies the torrent.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct HandshakePrefix {
    /// What the peer supports.
    pub reserved: ReservedBits,
    /// The torrent the peer wants (20 bytes; v2 torrents use a truncated hash).
    pub info_hash: [u8; 20],
}

/// A complete handshake.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Handshake {
    /// What the sender supports.
    pub reserved: ReservedBits,
    /// The torrent.
    pub info_hash: [u8; 20],
    /// The sender's id.
    pub peer_id: PeerId,
}

/// Checks what has arrived of the protocol string, so garbage is refused after
/// one byte rather than after 68.
fn check_protocol(buf: &[u8]) -> Result<(), WireError> {
    let seen = buf.len().min(PROTOCOL.len() + 1);
    match buf[..seen].split_first() {
        None => Ok(()),
        Some((&len, rest)) if len as usize == PROTOCOL.len() && PROTOCOL.starts_with(rest) => {
            Ok(())
        }
        Some(_) => Err(WireError::BadHandshake),
    }
}

/// Reads the first 48 bytes. `Ok(None)` means more bytes are needed.
pub fn decode_prefix(buf: &[u8]) -> Result<Option<HandshakePrefix>, WireError> {
    check_protocol(buf)?;
    let Some(head) = buf.get(..PREFIX_LEN) else {
        return Ok(None);
    };
    let mut reserved = [0u8; 8];
    reserved.copy_from_slice(&head[20..28]);
    let mut info_hash = [0u8; 20];
    info_hash.copy_from_slice(&head[28..48]);
    Ok(Some(HandshakePrefix {
        reserved: ReservedBits(reserved),
        info_hash,
    }))
}

impl Handshake {
    /// Reads a whole handshake from the front of `buf`; `Ok(None)` means more bytes are
    /// needed. The caller then discards [`HANDSHAKE_LEN`] bytes.
    pub fn decode(buf: &[u8]) -> Result<Option<Self>, WireError> {
        let Some(prefix) = decode_prefix(buf)? else {
            return Ok(None);
        };
        let Some(id) = buf.get(PREFIX_LEN..HANDSHAKE_LEN) else {
            return Ok(None);
        };
        let mut peer_id = [0u8; 20];
        peer_id.copy_from_slice(id);
        Ok(Some(Self {
            reserved: prefix.reserved,
            info_hash: prefix.info_hash,
            peer_id: PeerId::from_bytes(peer_id),
        }))
    }

    /// The 68 bytes to send.
    pub fn encode(&self) -> [u8; HANDSHAKE_LEN] {
        let mut out = [0u8; HANDSHAKE_LEN];
        out[0] = PROTOCOL.len() as u8;
        out[1..20].copy_from_slice(PROTOCOL);
        out[20..28].copy_from_slice(self.reserved.as_bytes());
        out[28..48].copy_from_slice(&self.info_hash);
        out[48..].copy_from_slice(self.peer_id.as_bytes());
        out
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample() -> Handshake {
        Handshake {
            reserved: ReservedBits::arivi(),
            info_hash: [7; 20],
            peer_id: PeerId::azureus(*b"AR", *b"0100", [1; 12]),
        }
    }

    #[test]
    fn round_trip_and_layout() {
        let bytes = sample().encode();
        assert_eq!(bytes[..20], *b"\x13BitTorrent protocol");
        assert_eq!(bytes[20..28], [0, 0, 0, 0, 0, 0x10, 0, 0x05]);
        assert_eq!(Handshake::decode(&bytes), Ok(Some(sample())));
    }

    #[test]
    fn partial_input_waits_and_garbage_fails_early() {
        let bytes = sample().encode();
        for cut in 0..HANDSHAKE_LEN {
            assert_eq!(Handshake::decode(&bytes[..cut]), Ok(None), "cut at {cut}");
        }
        assert!(decode_prefix(&bytes[..47]).expect("valid so far").is_none());
        assert!(decode_prefix(&bytes[..48]).expect("valid").is_some());
        assert_eq!(Handshake::decode(b"G"), Err(WireError::BadHandshake));
        assert_eq!(
            Handshake::decode(b"\x13BitTorrenT"),
            Err(WireError::BadHandshake)
        );
        assert_eq!(
            Handshake::decode(b"\x12BitTorrent protocol"),
            Err(WireError::BadHandshake)
        );
        assert_eq!(
            Handshake::decode(b"GET / HTTP/1.1\r\n"),
            Err(WireError::BadHandshake)
        );
    }

    #[test]
    fn feature_bits() {
        let ours = ReservedBits::arivi();
        assert!(ours.extension_protocol() && ours.dht() && ours.fast() && !ours.v2_upgrade());
        assert!(ours.with_v2_upgrade().v2_upgrade());
        assert!(!ReservedBits::default().fast());
    }
}

//! Everything the wire fuzz target checks, shared with the MemorySanitizer replay binary.

use arivi_core::{BlockRequest, PieceIndex};
use arivi_protocol::wire::{Codec, Event, Handshake, Message, PeerSession, ReservedBits, SessionConfig, WireError, decode_prefix};
use bytes::BytesMut;

/// Decodes `data` fed in pieces of `chunk` bytes; stops at the first error.
fn decode(codec: &Codec, data: &[u8], chunk: usize) -> (Vec<Message>, Option<WireError>) {
    let mut buf = BytesMut::new();
    let mut out = Vec::new();
    for part in data.chunks(chunk) {
        buf.extend_from_slice(part);
        loop {
            match codec.decode(&mut buf) {
                Ok(Some(m)) => out.push(m),
                Ok(None) => break,
                Err(e) => return (out, Some(e)),
            }
        }
    }
    (out, None)
}

pub fn check(data: &[u8]) {
    let [pieces, flags, chunk, rest @ ..] = data else { return };
    let num_pieces = u32::from(*pieces) % 200 + 1;
    let chunk = usize::from(*chunk) % 64 + 1;

    // The handshake parsers must accept any bytes without panicking, and agree with each other.
    if let Ok(Some(full)) = Handshake::decode(rest) {
        let prefix = decode_prefix(rest).expect("prefix of a valid handshake").expect("complete");
        assert_eq!((prefix.reserved, prefix.info_hash), (full.reserved, full.info_hash));
        assert_eq!(Handshake::decode(&full.encode()), Ok(Some(full)));
    }

    // Fragmentation never changes what is decoded.
    let codec = Codec::with_max_message_len(if flags & 4 == 0 { 70_000 } else { 64 });
    let (whole, whole_error) = decode(&codec, rest, rest.len().max(1));
    let (chunked, chunked_error) = decode(&codec, rest, chunk);
    assert_eq!(whole, chunked);
    assert_eq!(whole_error, chunked_error);

    // Every decoded message encodes back to itself.
    let big = Codec::with_max_message_len(u32::MAX);
    for message in &whole {
        let bytes = message.to_bytes();
        assert_eq!(bytes.len(), message.encoded_len());
        let (again, error) = decode(&big, &bytes, bytes.len());
        assert_eq!((again.as_slice(), error), (std::slice::from_ref(message), None));
    }

    // The state machine takes whatever arrives and then keeps working.
    let reserved = |bit: u8, byte: usize, mask: u8| {
        let mut raw = [0u8; 8];
        if flags & bit != 0 {
            raw[byte] = mask;
        }
        raw
    };
    let mut both = reserved(1, 7, 0x04);
    both[5] = if flags & 2 != 0 { 0x10 } else { 0 };
    let both = ReservedBits::from_bytes(both);
    let mut session = PeerSession::new(SessionConfig::new(num_pieces), both, both);
    for message in whole {
        match session.receive(message) {
            Ok(Event::Request(r)) => {
                if flags & 8 == 0 { session.serve(r); } else { session.reject(r); }
            }
            Ok(Event::PeerHas(p)) => {
                let _ = session.request(BlockRequest { piece: p, begin: 0, length: 16384 });
            }
            Ok(Event::PeerPieces { .. }) => {
                session.unchoke();
                session.interested();
                for p in 0..num_pieces.min(8) {
                    let _ = session.request(BlockRequest { piece: PieceIndex::new(p), begin: 0, length: 100 });
                }
                session.choke();
            }
            Ok(_) => {}
            Err(_) => return,
        }
        assert!(session.outbound_requests() <= 500 && session.inbound_requests() <= 500);
        assert_eq!(session.peer_pieces().len(), num_pieces);
    }
}

//! Property tests of the wire layer.

use std::net::{IpAddr, Ipv4Addr, Ipv6Addr};

use arivi_core::{BlockRequest, PieceIndex};
use arivi_protocol::wire::{
    Codec, Handshake, Message, PeerId, ReservedBits, WireError, allowed_fast_set, decode_prefix,
};
use bytes::{Bytes, BytesMut};
use proptest::prelude::*;

fn piece() -> impl Strategy<Value = PieceIndex> {
    any::<u32>().prop_map(PieceIndex::new)
}

fn block_request() -> impl Strategy<Value = BlockRequest> {
    (piece(), any::<u32>(), any::<u32>()).prop_map(|(piece, begin, length)| BlockRequest {
        piece,
        begin,
        length,
    })
}

fn payload() -> impl Strategy<Value = Bytes> {
    prop::collection::vec(any::<u8>(), 0..64).prop_map(Bytes::from)
}

/// Any message the codec can represent, except `Unknown` ids that collide with known ones.
fn message() -> impl Strategy<Value = Message> {
    prop_oneof![
        Just(Message::KeepAlive),
        Just(Message::Choke),
        Just(Message::Unchoke),
        Just(Message::Interested),
        Just(Message::NotInterested),
        piece().prop_map(Message::Have),
        payload().prop_map(Message::Bitfield),
        block_request().prop_map(Message::Request),
        (piece(), any::<u32>(), payload()).prop_map(|(piece, begin, data)| Message::Piece {
            piece,
            begin,
            data
        }),
        block_request().prop_map(Message::Cancel),
        any::<u16>().prop_map(Message::Port),
        piece().prop_map(Message::Suggest),
        Just(Message::HaveAll),
        Just(Message::HaveNone),
        block_request().prop_map(Message::RejectRequest),
        piece().prop_map(Message::AllowedFast),
        (any::<u8>(), payload()).prop_map(|(id, payload)| Message::Extended { id, payload }),
        (prop_oneof![10u8..13, 18u8..20, 21u8..=255], payload())
            .prop_map(|(id, payload)| Message::Unknown { id, payload }),
    ]
}

fn decode_stream(chunks: &[&[u8]]) -> Result<Vec<Message>, WireError> {
    let codec = Codec::default();
    let mut buf = BytesMut::new();
    let mut out = Vec::new();
    for chunk in chunks {
        buf.extend_from_slice(chunk);
        while let Some(m) = codec.decode(&mut buf)? {
            out.push(m);
        }
    }
    Ok(out)
}

proptest! {
    #[test]
    fn encode_then_decode_is_the_identity(messages in prop::collection::vec(message(), 0..20)) {
        let mut buf = BytesMut::new();
        for m in &messages {
            let before = buf.len();
            m.encode_into(&mut buf);
            prop_assert_eq!(buf.len() - before, m.encoded_len());
        }
        prop_assert_eq!(decode_stream(&[&buf]), Ok(messages));
    }

    /// TCP may deliver bytes in any pieces; the result must not depend on where it cuts.
    #[test]
    fn fragmentation_does_not_change_the_result(
        messages in prop::collection::vec(message(), 1..12),
        cuts in prop::collection::vec(1usize..40, 1..30),
    ) {
        let whole: Vec<u8> = messages.iter().flat_map(|m| m.to_bytes()).collect();
        let mut chunks: Vec<&[u8]> = Vec::new();
        let mut rest = &whole[..];
        for cut in cuts.iter().cycle() {
            if rest.is_empty() { break; }
            let (head, tail) = rest.split_at((*cut).min(rest.len()));
            chunks.push(head);
            rest = tail;
        }
        prop_assert_eq!(decode_stream(&chunks), Ok(messages));
    }

    #[test]
    fn byte_by_byte_works_too(messages in prop::collection::vec(message(), 1..6)) {
        let whole: Vec<u8> = messages.iter().flat_map(|m| m.to_bytes()).collect();
        let chunks: Vec<&[u8]> = whole.chunks(1).collect();
        prop_assert_eq!(decode_stream(&chunks), Ok(messages));
    }

    /// Whatever arrives, decoding returns messages or an error, never panics, and
    /// never produces more data than it was given.
    #[test]
    fn arbitrary_bytes_never_panic(data in prop::collection::vec(any::<u8>(), 0..400), max in 0u32..600) {
        let codec = Codec::with_max_message_len(max);
        let mut buf = BytesMut::from(&data[..]);
        let mut produced = 0usize;
        while let Ok(Some(m)) = codec.decode(&mut buf) {
            produced += m.encoded_len();
        }
        prop_assert!(produced <= data.len());
    }

    #[test]
    fn handshake_round_trip(reserved in any::<[u8; 8]>(), info_hash in any::<[u8; 20]>(), id in any::<[u8; 20]>()) {
        let h = Handshake { reserved: ReservedBits::from_bytes(reserved), info_hash, peer_id: PeerId::from_bytes(id) };
        let bytes = h.encode();
        prop_assert_eq!(Handshake::decode(&bytes), Ok(Some(h)));
        let prefix = decode_prefix(&bytes[..48]).expect("valid").expect("complete");
        prop_assert_eq!((prefix.reserved, prefix.info_hash), (h.reserved, h.info_hash));
    }

    #[test]
    fn handshake_decoder_never_panics(data in prop::collection::vec(any::<u8>(), 0..100)) {
        let _ = Handshake::decode(&data);
        let _ = decode_prefix(&data);
    }

    #[test]
    fn allowed_fast_sets_are_valid(
        v4 in any::<[u8; 4]>(), v6 in any::<[u8; 16]>(), use_v6 in any::<bool>(),
        info_hash in any::<[u8; 20]>(), num_pieces in 0u32..3000, count in 0usize..40,
    ) {
        let ip = if use_v6 { IpAddr::V6(Ipv6Addr::from(v6)) } else { IpAddr::V4(Ipv4Addr::from(v4)) };
        let set = allowed_fast_set(ip, &info_hash, num_pieces, count);
        prop_assert_eq!(set.len(), count.min(num_pieces as usize));
        let mut seen = std::collections::HashSet::new();
        for p in &set {
            prop_assert!(p.get() < num_pieces);
            prop_assert!(seen.insert(*p), "duplicate");
        }
        prop_assert_eq!(&set, &allowed_fast_set(ip, &info_hash, num_pieces, count), "deterministic");
    }
}

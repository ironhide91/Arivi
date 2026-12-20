//! Arivi against an independent reference encoder (`tools/gen_wire_vectors.py`), written from the BEPs.

use arivi_core::{BlockRequest, PieceIndex};
use arivi_protocol::wire::{Codec, Handshake, Message, PeerId, ReservedBits};
use bytes::{Bytes, BytesMut};

fn hex(text: &str) -> Vec<u8> {
    (0..text.len() / 2)
        .map(|i| u8::from_str_radix(&text[2 * i..2 * i + 2], 16).expect("hex"))
        .collect()
}

fn num(text: &str) -> u32 {
    text.parse().expect("number")
}

fn request(args: &[&str]) -> BlockRequest {
    BlockRequest {
        piece: PieceIndex::new(num(args[0])),
        begin: num(args[1]),
        length: num(args[2]),
    }
}

fn expected(kind: &str, args: &str) -> Message {
    let a: Vec<&str> = args.split(' ').collect();
    let payload = |i: usize| Bytes::from(hex(a.get(i).copied().unwrap_or("")));
    match kind {
        "keepalive" => Message::KeepAlive,
        "choke" => Message::Choke,
        "unchoke" => Message::Unchoke,
        "interested" => Message::Interested,
        "notinterested" => Message::NotInterested,
        "have" => Message::Have(PieceIndex::new(num(a[0]))),
        "bitfield" => Message::Bitfield(payload(0)),
        "request" => Message::Request(request(&a)),
        "piece" => Message::Piece {
            piece: PieceIndex::new(num(a[0])),
            begin: num(a[1]),
            data: payload(2),
        },
        "cancel" => Message::Cancel(request(&a)),
        "port" => Message::Port(a[0].parse().expect("port")),
        "suggest" => Message::Suggest(PieceIndex::new(num(a[0]))),
        "haveall" => Message::HaveAll,
        "havenone" => Message::HaveNone,
        "reject" => Message::RejectRequest(request(&a)),
        "allowedfast" => Message::AllowedFast(PieceIndex::new(num(a[0]))),
        "extended" => Message::Extended {
            id: a[0].parse().expect("id"),
            payload: payload(1),
        },
        "unknown" => Message::Unknown {
            id: a[0].parse().expect("id"),
            payload: payload(1),
        },
        other => panic!("unknown vector kind {other}"),
    }
}

fn decode_all(bytes: &[u8]) -> Vec<Message> {
    let mut buf = BytesMut::from(bytes);
    let mut out = Vec::new();
    while let Some(m) = Codec::default().decode(&mut buf).expect("valid") {
        out.push(m);
    }
    assert!(buf.is_empty(), "bytes left over");
    out
}

fn vectors() -> Vec<(String, String, Vec<u8>)> {
    let path = concat!(
        env!("CARGO_MANIFEST_DIR"),
        "/tests/fixtures/wire_vectors.txt"
    );
    std::fs::read_to_string(path)
        .expect("vector file")
        .lines()
        .map(|line| {
            let mut parts = line.splitn(3, '|');
            (
                parts.next().expect("kind").to_owned(),
                parts.next().expect("args").to_owned(),
                hex(parts.next().expect("hex")),
            )
        })
        .collect()
}

#[test]
fn messages_match_the_reference_in_both_directions() {
    let mut checked = 0;
    for (kind, args, bytes) in vectors() {
        if kind == "handshake" || kind == "stream" {
            continue;
        }
        let message = expected(&kind, &args);
        assert_eq!(message.to_bytes()[..], bytes[..], "encoding {kind} {args}");
        assert_eq!(decode_all(&bytes), [message], "decoding {kind} {args}");
        checked += 1;
    }
    assert!(checked >= 20, "only {checked} vectors");
}

#[test]
fn the_reference_stream_decodes_to_the_same_messages() {
    let all = vectors();
    let messages: Vec<Message> = all
        .iter()
        .filter(|(kind, _, _)| kind != "handshake" && kind != "stream")
        .map(|(kind, args, _)| expected(kind, args))
        .collect();
    let (_, count, stream) = all
        .iter()
        .find(|(kind, _, _)| kind == "stream")
        .expect("stream vector");
    assert_eq!(count.parse::<usize>().expect("count"), messages.len());
    assert_eq!(decode_all(stream), messages);
}

#[test]
fn handshakes_match_the_reference() {
    let mut checked = 0;
    for (kind, args, bytes) in vectors() {
        if kind != "handshake" {
            continue;
        }
        let a: Vec<&str> = args.split(' ').collect();
        let handshake = Handshake {
            reserved: ReservedBits::from_bytes(hex(a[0]).try_into().expect("8 bytes")),
            info_hash: hex(a[1]).try_into().expect("20 bytes"),
            peer_id: PeerId::from_bytes(hex(a[2]).try_into().expect("20 bytes")),
        };
        assert_eq!(handshake.encode()[..], bytes[..]);
        assert_eq!(Handshake::decode(&bytes), Ok(Some(handshake)));
        checked += 1;
    }
    assert_eq!(checked, 3);
}

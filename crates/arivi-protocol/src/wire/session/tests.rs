use arivi_core::Bitfield;
use proptest::prelude::*;

use super::*;

const PIECES: u32 = 100;

fn piece(n: u32) -> PieceIndex {
    PieceIndex::new(n)
}

fn req(p: u32, begin: u32, length: u32) -> BlockRequest {
    BlockRequest {
        piece: piece(p),
        begin,
        length,
    }
}

fn make(fast: bool, extensions: bool) -> PeerSession {
    let bits = |fast, ext| {
        let mut raw = [0u8; 8];
        raw[7] = if fast { 0x04 } else { 0 };
        raw[5] = if ext { 0x10 } else { 0 };
        ReservedBits::from_bytes(raw)
    };
    PeerSession::new(
        SessionConfig::new(PIECES),
        bits(fast, extensions),
        bits(fast, extensions),
    )
}

fn bitfield_all() -> Message {
    Message::Bitfield(Bytes::copy_from_slice(Bitfield::all(PIECES).as_bytes()))
}

#[test]
fn starts_choked_and_uninterested() {
    let s = make(true, true);
    assert!(s.am_choking() && s.peer_choking() && !s.am_interested() && !s.peer_interested());
    assert_eq!(s.peer_pieces().count(), 0);
}

#[test]
fn features_need_both_sides() {
    let ours = ReservedBits::arivi();
    let s = PeerSession::new(SessionConfig::new(PIECES), ours, ReservedBits::default());
    assert!(!s.fast_extension() && !s.extension_protocol());
    let s = PeerSession::new(SessionConfig::new(PIECES), ours, ours);
    assert!(s.fast_extension() && s.extension_protocol());
}

#[test]
fn flags_follow_messages() {
    let mut s = make(false, false);
    assert_eq!(s.receive(Message::Unchoke), Ok(Event::Unchoked));
    assert!(!s.peer_choking());
    assert_eq!(s.receive(Message::Interested), Ok(Event::Interested));
    assert!(s.peer_interested());
    assert_eq!(s.receive(Message::NotInterested), Ok(Event::NotInterested));
    assert_eq!(s.receive(Message::KeepAlive), Ok(Event::KeepAlive));
    assert_eq!(s.receive(Message::Port(6881)), Ok(Event::Port(6881)));
    assert_eq!(
        s.receive(Message::Unknown {
            id: 77,
            payload: Bytes::new()
        }),
        Ok(Event::Unknown(77))
    );
}

#[test]
fn have_and_bitfield() {
    let mut s = make(false, false);
    assert_eq!(
        s.receive(Message::Have(piece(5))),
        Ok(Event::PeerHas(piece(5)))
    );
    assert_eq!(s.receive(Message::Have(piece(5))), Ok(Event::Ignored));
    assert_eq!(
        s.receive(Message::Have(piece(100))),
        Err(ProtocolError::PieceOutOfRange(100))
    );
    assert_eq!(
        s.receive(bitfield_all()),
        Ok(Event::PeerPieces { count: 100 })
    );
    assert!(s.peer_pieces().is_complete());
    // wrong size is fatal; spare bits are forgiven
    assert!(matches!(
        s.receive(Message::Bitfield(Bytes::from_static(&[0; 5]))),
        Err(ProtocolError::InvalidBitfield(_))
    ));
    let mut dirty = vec![0xff; 13];
    dirty[12] = 0xff; // 100 pieces leave 4 spare bits in the last byte
    assert_eq!(
        s.receive(Message::Bitfield(dirty.into())),
        Ok(Event::PeerPieces { count: 100 })
    );
}

#[test]
fn fast_messages_need_negotiation() {
    let mut s = make(false, true);
    let r = req(1, 0, 16384);
    for message in [
        Message::HaveAll,
        Message::HaveNone,
        Message::Suggest(piece(1)),
        Message::AllowedFast(piece(1)),
        Message::RejectRequest(r),
    ] {
        let name = message.name();
        assert_eq!(
            s.receive(message),
            Err(ProtocolError::FastNotNegotiated(name))
        );
    }
    let mut s = make(true, true);
    assert_eq!(
        s.receive(Message::HaveAll),
        Ok(Event::PeerPieces { count: 100 })
    );
    assert_eq!(
        s.receive(Message::HaveNone),
        Ok(Event::PeerPieces { count: 0 })
    );
    assert_eq!(
        s.receive(Message::Suggest(piece(3))),
        Ok(Event::Suggest(piece(3)))
    );
    assert_eq!(
        s.receive(Message::Suggest(piece(300))),
        Err(ProtocolError::PieceOutOfRange(300))
    );
}

#[test]
fn extended_messages_need_negotiation() {
    let message = Message::Extended {
        id: 0,
        payload: Bytes::from_static(b"de"),
    };
    assert_eq!(
        make(false, false).receive(message.clone()),
        Err(ProtocolError::ExtensionsNotNegotiated)
    );
    assert_eq!(
        make(false, true).receive(message),
        Ok(Event::Extended {
            id: 0,
            payload: Bytes::from_static(b"de")
        })
    );
}

#[test]
fn requesting_blocks() {
    let mut s = make(false, false);
    let r = req(7, 0, 16384);
    assert_eq!(s.request(r), Err(RequestError::PeerLacksPiece));
    s.receive(Message::Have(piece(7))).expect("have");
    assert_eq!(s.request(r), Err(RequestError::Choked));
    s.receive(Message::Unchoke).expect("unchoke");
    assert_eq!(s.request(req(100, 0, 16384)), Err(RequestError::Invalid));
    assert_eq!(s.request(req(7, 0, 0)), Err(RequestError::Invalid));
    assert_eq!(s.request(req(7, 0, 1 << 20)), Err(RequestError::Invalid));
    assert_eq!(s.request(r), Ok(Message::Request(r)));
    assert_eq!(s.request(r), Err(RequestError::Duplicate));
    assert_eq!(s.outbound_requests(), 1);

    let data = Bytes::from(vec![1u8; 16384]);
    assert_eq!(
        s.receive(Message::Piece {
            piece: piece(7),
            begin: 0,
            data: data.clone()
        }),
        Ok(Event::Block {
            request: r,
            data: data.clone()
        })
    );
    assert_eq!(s.outbound_requests(), 0);
    // the same block again is no longer wanted
    assert_eq!(
        s.receive(Message::Piece {
            piece: piece(7),
            begin: 0,
            data
        }),
        Ok(Event::UnrequestedBlock(r))
    );
}

#[test]
fn cancel_then_late_block() {
    let mut s = make(false, false);
    s.receive(Message::Have(piece(1))).expect("have");
    s.receive(Message::Unchoke).expect("unchoke");
    let r = req(1, 0, 100);
    s.request(r).expect("request");
    assert_eq!(s.cancel(r), Some(Message::Cancel(r)));
    assert_eq!(s.cancel(r), None);
    // the peer may already have been sending it
    let late = Message::Piece {
        piece: piece(1),
        begin: 0,
        data: Bytes::from(vec![0; 100]),
    };
    assert_eq!(s.receive(late), Ok(Event::UnrequestedBlock(r)));
}

#[test]
fn queue_limit_applies_to_our_requests() {
    let config = SessionConfig {
        max_outbound_requests: 2,
        ..SessionConfig::new(PIECES)
    };
    let mut s = PeerSession::new(config, ReservedBits::default(), ReservedBits::default());
    s.receive(bitfield_all()).expect("bitfield");
    s.receive(Message::Unchoke).expect("unchoke");
    assert!(s.request(req(0, 0, 10)).is_ok() && s.request(req(0, 10, 10)).is_ok());
    assert_eq!(s.request(req(0, 20, 10)), Err(RequestError::QueueFull));
}

#[test]
fn choke_without_fast_voids_requests() {
    let mut s = make(false, false);
    s.receive(bitfield_all()).expect("bitfield");
    s.receive(Message::Unchoke).expect("unchoke");
    let (a, b) = (req(1, 0, 10), req(2, 0, 10));
    s.request(a).expect("a");
    s.request(b).expect("b");
    let Ok(Event::Choked { mut dropped }) = s.receive(Message::Choke) else {
        panic!("expected choke")
    };
    dropped.sort_by_key(|r| r.piece);
    assert_eq!(dropped, [a, b]);
    assert_eq!(s.outbound_requests(), 0);
}

#[test]
fn choke_with_fast_keeps_requests_until_rejected() {
    let mut s = make(true, false);
    s.receive(bitfield_all()).expect("bitfield");
    s.receive(Message::Unchoke).expect("unchoke");
    let r = req(1, 0, 10);
    s.request(r).expect("request");
    assert_eq!(
        s.receive(Message::Choke),
        Ok(Event::Choked { dropped: vec![] })
    );
    assert_eq!(s.outbound_requests(), 1);
    assert_eq!(
        s.receive(Message::RejectRequest(r)),
        Ok(Event::RequestRejected(r))
    );
    assert_eq!(
        s.receive(Message::RejectRequest(r)),
        Ok(Event::UnknownReject(r))
    );
    assert_eq!(s.outbound_requests(), 0);
}

#[test]
fn allowed_fast_pieces_can_be_requested_while_choked() {
    let mut s = make(true, false);
    s.receive(bitfield_all()).expect("bitfield");
    assert_eq!(s.request(req(9, 0, 10)), Err(RequestError::Choked));
    assert_eq!(
        s.receive(Message::AllowedFast(piece(9))),
        Ok(Event::AllowedFast(piece(9)))
    );
    assert!(s.can_request(piece(9)) && !s.can_request(piece(10)));
    assert!(s.request(req(9, 0, 10)).is_ok());
    assert_eq!(s.allowed_fast_from_peer(), [piece(9)]);
    // duplicates are not stored twice
    s.receive(Message::AllowedFast(piece(9))).expect("again");
    assert_eq!(s.allowed_fast_from_peer().len(), 1);
}

#[test]
fn allowed_fast_list_is_bounded() {
    let config = SessionConfig {
        max_allowed_fast: 3,
        ..SessionConfig::new(PIECES)
    };
    let both = ReservedBits::arivi();
    let mut s = PeerSession::new(config, both, both);
    for p in 0..50 {
        s.receive(Message::AllowedFast(piece(p))).expect("allowed");
    }
    assert_eq!(s.allowed_fast_from_peer().len(), 3);
}

#[test]
fn serving_requests() {
    let mut s = make(true, false);
    let r = req(4, 0, 16384);
    // choked: refused, but a race, not misbehaviour
    assert_eq!(
        s.receive(Message::Request(r)),
        Ok(Event::RequestRefused {
            request: r,
            reason: Refusal::Choked
        })
    );
    assert_eq!(s.unchoke(), Some(Message::Unchoke));
    assert_eq!(s.unchoke(), None);
    assert_eq!(s.receive(Message::Request(r)), Ok(Event::Request(r)));
    assert_eq!(
        s.receive(Message::Request(r)),
        Ok(Event::RequestRefused {
            request: r,
            reason: Refusal::Duplicate
        })
    );
    assert_eq!(s.inbound_requests(), 1);
    assert!(s.serve(r));
    assert!(!s.serve(r), "a block is served once");
    // cancel before serving
    s.receive(Message::Request(r)).expect("again");
    assert_eq!(s.receive(Message::Cancel(r)), Ok(Event::Cancelled(r)));
    assert!(!s.serve(r));
    assert_eq!(s.receive(Message::Cancel(r)), Ok(Event::Ignored));
}

#[test]
fn invalid_requests_are_counted_then_fatal() {
    let config = SessionConfig {
        max_invalid_requests: 3,
        ..SessionConfig::new(PIECES)
    };
    let mut s = PeerSession::new(config, ReservedBits::default(), ReservedBits::default());
    s.unchoke();
    for _ in 0..3 {
        assert!(matches!(
            s.receive(Message::Request(req(500, 0, 10))),
            Ok(Event::RequestRefused {
                reason: Refusal::OutOfRange,
                ..
            })
        ));
    }
    assert_eq!(
        s.receive(Message::Request(req(1, 0, 0))),
        Err(ProtocolError::TooManyInvalidRequests)
    );
    // races never count
    let mut s = make(false, false);
    for _ in 0..200 {
        assert!(matches!(
            s.receive(Message::Request(req(1, 0, 10))),
            Ok(Event::RequestRefused {
                reason: Refusal::Choked,
                ..
            })
        ));
    }
}

#[test]
fn inbound_queue_is_bounded() {
    let config = SessionConfig {
        max_inbound_requests: 2,
        ..SessionConfig::new(PIECES)
    };
    let mut s = PeerSession::new(config, ReservedBits::default(), ReservedBits::default());
    s.unchoke();
    assert!(matches!(
        s.receive(Message::Request(req(1, 0, 10))),
        Ok(Event::Request(_))
    ));
    assert!(matches!(
        s.receive(Message::Request(req(1, 10, 10))),
        Ok(Event::Request(_))
    ));
    assert!(matches!(
        s.receive(Message::Request(req(1, 20, 10))),
        Ok(Event::RequestRefused {
            reason: Refusal::QueueFull,
            ..
        })
    ));
}

#[test]
fn our_choke_rejects_waiting_requests_with_fast() {
    let mut s = make(true, false);
    s.unchoke();
    let (a, b) = (req(1, 0, 10), req(2, 0, 10));
    s.receive(Message::Request(a)).expect("a");
    s.receive(Message::Request(b)).expect("b");
    // piece 2 is allowed fast, so its request survives a choke
    assert_eq!(s.allow_fast(piece(2)), Some(Message::AllowedFast(piece(2))));
    assert_eq!(s.allow_fast(piece(2)), None);
    assert_eq!(s.choke(), vec![Message::Choke, Message::RejectRequest(a)]);
    assert_eq!(s.inbound_requests(), 1);
    assert!(s.choke().is_empty(), "already choked");
    // while choked, allowed-fast pieces are still served and others refused
    assert!(matches!(
        s.receive(Message::Request(req(2, 10, 10))),
        Ok(Event::Request(_))
    ));
    assert!(matches!(
        s.receive(Message::Request(req(3, 0, 10))),
        Ok(Event::RequestRefused {
            reason: Refusal::Choked,
            ..
        })
    ));
}

#[test]
fn our_choke_without_fast_is_silent() {
    let mut s = make(false, false);
    s.unchoke();
    s.receive(Message::Request(req(1, 0, 10))).expect("request");
    assert_eq!(s.choke(), vec![Message::Choke]);
    assert_eq!(s.inbound_requests(), 0);
    assert_eq!(s.allow_fast(piece(1)), None);
    assert_eq!(s.reject(req(1, 0, 10)), None);
}

#[test]
fn interest_messages_only_on_change() {
    let mut s = make(false, false);
    assert_eq!(s.interested(), Some(Message::Interested));
    assert_eq!(s.interested(), None);
    assert_eq!(s.not_interested(), Some(Message::NotInterested));
    assert_eq!(s.not_interested(), None);
}

#[test]
fn announcing_our_pieces() {
    let fast = make(true, false);
    let plain = make(false, false);
    let (none, all, some) = (Bitfield::none(PIECES), Bitfield::all(PIECES), {
        let mut b = Bitfield::none(PIECES);
        b.set(piece(0));
        b
    });
    assert_eq!(fast.announce_pieces(&none), Message::HaveNone);
    assert_eq!(fast.announce_pieces(&all), Message::HaveAll);
    assert!(matches!(fast.announce_pieces(&some), Message::Bitfield(_)));
    assert!(
        matches!(plain.announce_pieces(&none), Message::Bitfield(b) if b.iter().all(|x| *x == 0))
    );
    assert!(matches!(plain.announce_pieces(&all), Message::Bitfield(_)));
}

// ---- property test: nothing a peer or the caller does breaks the invariants ----

#[derive(Debug, Clone)]
enum Op {
    Receive(Message),
    Choke,
    Unchoke,
    Interested,
    NotInterested,
    Request(BlockRequest),
    Cancel(BlockRequest),
    Serve(BlockRequest),
    Reject(BlockRequest),
    AllowFast(u32),
}

fn arb_request() -> impl Strategy<Value = BlockRequest> {
    (
        0u32..120,
        0u32..3,
        prop_oneof![Just(0u32), Just(1), Just(16384), Just(200_000)],
    )
        .prop_map(|(p, b, length)| BlockRequest {
            piece: piece(p),
            begin: b * 16384,
            length,
        })
}

fn arb_message() -> impl Strategy<Value = Message> {
    prop_oneof![
        Just(Message::KeepAlive),
        Just(Message::Choke),
        Just(Message::Unchoke),
        Just(Message::Interested),
        Just(Message::NotInterested),
        (0u32..120).prop_map(|p| Message::Have(piece(p))),
        prop::collection::vec(any::<u8>(), 0..20).prop_map(|v| Message::Bitfield(v.into())),
        arb_request().prop_map(Message::Request),
        arb_request().prop_map(Message::Cancel),
        arb_request().prop_map(Message::RejectRequest),
        (arb_request(), 0..3usize).prop_map(|(r, n)| Message::Piece {
            piece: r.piece,
            begin: r.begin,
            data: vec![0; [1, 16384, 5][n]].into()
        }),
        (0u32..120).prop_map(|p| Message::Suggest(piece(p))),
        (0u32..120).prop_map(|p| Message::AllowedFast(piece(p))),
        Just(Message::HaveAll),
        Just(Message::HaveNone),
        any::<u16>().prop_map(Message::Port),
        (any::<u8>(), 0..4usize).prop_map(|(id, n)| Message::Extended {
            id,
            payload: vec![0; n].into()
        }),
        (30u8..250).prop_map(|id| Message::Unknown {
            id,
            payload: Bytes::new()
        }),
    ]
}

fn arb_op() -> impl Strategy<Value = Op> {
    prop_oneof![
        6 => arb_message().prop_map(Op::Receive),
        1 => Just(Op::Choke),
        1 => Just(Op::Unchoke),
        1 => Just(Op::Interested),
        1 => Just(Op::NotInterested),
        4 => arb_request().prop_map(Op::Request),
        1 => arb_request().prop_map(Op::Cancel),
        2 => arb_request().prop_map(Op::Serve),
        1 => arb_request().prop_map(Op::Reject),
        1 => (0u32..120).prop_map(Op::AllowFast),
    ]
}

impl PeerSession {
    fn invariants_hold(&self) -> bool {
        let in_range = |p: &PieceIndex| p.get() < self.config.num_pieces;
        let unique = |v: &[PieceIndex]| v.iter().collect::<HashSet<_>>().len() == v.len();
        self.outbound.len() <= self.config.max_outbound_requests
            && self.inbound.len() <= self.config.max_inbound_requests
            && self.outbound.iter().all(|r| {
                in_range(&r.piece) && r.length > 0 && r.length <= self.config.max_block_length
            })
            && self.inbound.iter().all(|r| {
                in_range(&r.piece) && r.length > 0 && r.length <= self.config.max_block_length
            })
            && self.inbound.iter().collect::<HashSet<_>>().len() == self.inbound.len()
            && self.allowed_fast_from_peer.iter().all(in_range)
            && self.allowed_fast_to_peer.iter().all(in_range)
            && unique(&self.allowed_fast_from_peer)
            && unique(&self.allowed_fast_to_peer)
            && self.allowed_fast_from_peer.len() <= self.config.max_allowed_fast
            && self.peer_pieces.len() == self.config.num_pieces
            && self.peer_pieces.count() == self.peer_pieces.iter_set().count() as u32
    }
}

proptest! {
    #[test]
    fn invariants_survive_any_sequence(ops in prop::collection::vec(arb_op(), 0..120), fast in any::<bool>(), tiny in any::<bool>()) {
        let mut config = SessionConfig::new(PIECES);
        if tiny {
            config.max_inbound_requests = 3;
            config.max_outbound_requests = 3;
            config.max_allowed_fast = 2;
            config.max_invalid_requests = 5;
        }
        let both = if fast { ReservedBits::arivi() } else { ReservedBits::default() };
        let mut s = PeerSession::new(config, both, both);
        let mut open = true;
        for op in ops {
            match op {
                Op::Receive(m) => open &= s.receive(m).is_ok(),
                Op::Choke => { s.choke(); }
                Op::Unchoke => { s.unchoke(); }
                Op::Interested => { s.interested(); }
                Op::NotInterested => { s.not_interested(); }
                Op::Request(r) => { let _ = s.request(r); }
                Op::Cancel(r) => { s.cancel(r); }
                Op::Serve(r) => { s.serve(r); }
                Op::Reject(r) => { s.reject(r); }
                Op::AllowFast(p) => { s.allow_fast(piece(p)); }
            }
            prop_assert!(s.invariants_hold(), "after {:?}", s);
            if !open { break; }
        }
    }
}

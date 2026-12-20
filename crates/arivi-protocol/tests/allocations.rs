//! Counts heap allocations on the per-message hot paths. One test only: counters are process-wide.

#![forbid(unsafe_code)]

use std::hint::black_box;

use arivi_core::{BlockRequest, PieceIndex};
use arivi_protocol::wire::{
    Codec, Event, Message, PeerSession, ReservedBits, SessionConfig, piece_header,
};
use bytes::{Bytes, BytesMut};

#[global_allocator]
static ALLOC: dhat::Alloc = dhat::Alloc;

fn allocations(f: impl FnOnce()) -> u64 {
    let before = dhat::HeapStats::get().total_blocks;
    f();
    dhat::HeapStats::get().total_blocks - before
}

#[test]
fn per_message_costs() {
    let _profiler = dhat::Profiler::builder().testing().build();
    let codec = Codec::default();
    let r = |p: u32, b: u32| BlockRequest {
        piece: PieceIndex::new(p),
        begin: b * 16384,
        length: 16384,
    };

    // A read buffer's first `split_to` converts it to a shared representation, which allocates once.
    // After that, the same buffer decodes any number of messages without allocating, so the
    // numbers below are from the second round.
    let mut control_bytes = BytesMut::new();
    for i in 0..1000u32 {
        Message::Have(PieceIndex::new(i)).encode_into(&mut control_bytes);
        Message::Request(r(i, 0)).encode_into(&mut control_bytes);
        Message::Choke.encode_into(&mut control_bytes);
    }
    let block = Message::Piece {
        piece: PieceIndex::new(1),
        begin: 0,
        data: Bytes::from(vec![7u8; 16384]),
    };
    let mut block_bytes = BytesMut::new();
    for _ in 0..100 {
        block.encode_into(&mut block_bytes);
    }

    let mut buffer = BytesMut::new();
    let mut kept: Vec<Message> = Vec::with_capacity(128);
    let mut round = |bytes: &[u8], keep: bool| {
        buffer.extend_from_slice(bytes);
        let count = allocations(|| {
            while let Some(m) = codec.decode(&mut buffer).expect("valid") {
                // Blocks are kept alive, as a connection would until they are written to disk.
                if keep {
                    kept.push(black_box(m));
                } else {
                    black_box(m);
                }
            }
        });
        kept.clear();
        count
    };
    let first_round = round(&control_bytes, false);
    let control = round(&control_bytes, false);
    let piece_decode = round(&block_bytes, true);
    let piece_decode_again = round(&block_bytes, true);

    // Encoding into a reused buffer.
    let mut out = BytesMut::with_capacity(64 * 1024);
    block.encode_into(&mut out);
    out.clear();
    let encode = allocations(|| {
        for _ in 0..1000 {
            out.clear();
            block.encode_into(&mut out);
            Message::Request(r(1, 1)).encode_into(&mut out);
            black_box(piece_header(PieceIndex::new(1), 0, 16384));
        }
    });

    // The state machine after warm-up: serve a request and receive a block, repeatedly.
    let both = ReservedBits::arivi();
    let mut session = PeerSession::new(SessionConfig::new(1000), both, both);
    session.unchoke();
    session.receive(Message::HaveAll).expect("have all");
    session.receive(Message::Unchoke).expect("unchoke");
    let data = Bytes::from(vec![0u8; 16384]);
    let mut cycle = |i: u32| {
        let request = r(i % 1000, i % 4);
        let Ok(Event::Request(_)) = session.receive(Message::Request(request)) else {
            panic!("queued")
        };
        assert!(session.serve(request));
        session.request(request).expect("request");
        let Ok(Event::Block { .. }) = session.receive(Message::Piece {
            piece: request.piece,
            begin: request.begin,
            data: data.clone(),
        }) else {
            panic!("block")
        };
    };
    for i in 0..600 {
        cycle(i); // warm-up: lets the request tables grow once
    }
    let state_machine = allocations(|| {
        for i in 0..1000 {
            cycle(i);
        }
    });

    println!(
        "first round (includes the buffer's one-time promotion): {first_round}; decode 3000 control messages: {control} allocs; decode 100 blocks: {piece_decode}, again: {piece_decode_again}; encode 1000 blocks+requests into a reused buffer: {encode}; 1000 serve+request+block cycles: {state_machine}"
    );
    assert_eq!((control, piece_decode_again), (0, 0));
    assert_eq!(encode, 0);
    assert_eq!(state_machine, 0);
}

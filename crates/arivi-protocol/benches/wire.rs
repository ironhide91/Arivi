//! Wire protocol speed. Pure CPU: no sockets are involved.

use std::hint::black_box;
use std::net::IpAddr;

use arivi_core::{BlockRequest, PieceIndex};
use arivi_protocol::wire::{
    Codec, Event, Handshake, Message, PeerId, PeerSession, ReservedBits, SessionConfig,
    allowed_fast_set,
};
use bytes::{Bytes, BytesMut};
use criterion::{Criterion, Throughput, criterion_group, criterion_main};

fn request(p: u32, block: u32) -> BlockRequest {
    BlockRequest {
        piece: PieceIndex::new(p),
        begin: block * 16384,
        length: 16384,
    }
}

fn bench(c: &mut Criterion) {
    let codec = Codec::default();

    // 1000 small messages: have, request, choke.
    let mut small = BytesMut::new();
    for i in 0..334u32 {
        Message::Have(PieceIndex::new(i)).encode_into(&mut small);
        Message::Request(request(i, 0)).encode_into(&mut small);
        Message::Choke.encode_into(&mut small);
    }
    let small = small.freeze();
    let mut group = c.benchmark_group("decode");
    group.throughput(Throughput::Elements(1002));
    let mut buffer = BytesMut::new();
    group.bench_function("1002_small_messages", |b| {
        b.iter(|| {
            buffer.extend_from_slice(&small);
            while let Some(m) = codec.decode(&mut buffer).expect("valid") {
                black_box(m);
            }
        })
    });

    // 64 blocks of 16 KiB, the shape of a download.
    let block = Message::Piece {
        piece: PieceIndex::new(1),
        begin: 0,
        data: Bytes::from(vec![7u8; 16384]),
    };
    let mut blocks = BytesMut::new();
    for _ in 0..64 {
        block.encode_into(&mut blocks);
    }
    let blocks = blocks.freeze();
    group.throughput(Throughput::Bytes(blocks.len() as u64));
    group.bench_function("64_blocks_of_16KiB", |b| {
        b.iter(|| {
            buffer.extend_from_slice(&blocks);
            while let Some(m) = codec.decode(&mut buffer).expect("valid") {
                black_box(m);
            }
        })
    });
    group.finish();

    let mut group = c.benchmark_group("encode");
    group.throughput(Throughput::Bytes(16384 + 13));
    let mut out = BytesMut::with_capacity(32 * 1024);
    group.bench_function("block_16KiB_into_reused_buffer", |b| {
        b.iter(|| {
            out.clear();
            black_box(&block).encode_into(&mut out);
        })
    });
    group.throughput(Throughput::Elements(1));
    group.bench_function("request", |b| {
        b.iter(|| {
            out.clear();
            Message::Request(black_box(request(5, 1))).encode_into(&mut out);
        })
    });
    group.finish();

    let handshake = Handshake {
        reserved: ReservedBits::arivi(),
        info_hash: [3; 20],
        peer_id: PeerId::azureus(*b"AR", *b"0100", [9; 12]),
    };
    let bytes = handshake.encode();
    let mut group = c.benchmark_group("handshake");
    group.bench_function("encode", |b| b.iter(|| black_box(&handshake).encode()));
    group.bench_function("decode", |b| {
        b.iter(|| Handshake::decode(black_box(&bytes)))
    });
    group.finish();

    let ip: IpAddr = "80.4.4.200".parse().expect("ip");
    c.bench_function("allowed_fast_set_5_of_1313", |b| {
        b.iter(|| allowed_fast_set(black_box(ip), &[0xaa; 20], 1313, 5))
    });

    // Serving: receive a request, answer it; and downloading: send a request, receive its block.
    let both = ReservedBits::arivi();
    let mut session = PeerSession::new(SessionConfig::new(1000), both, both);
    session.unchoke();
    session.receive(Message::HaveAll).expect("have all");
    session.receive(Message::Unchoke).expect("unchoke");
    let data = Bytes::from(vec![0u8; 16384]);
    let mut i = 0u32;
    c.bench_function("session_serve_and_download_cycle", |b| {
        b.iter(|| {
            i = i.wrapping_add(1);
            let r = request(i % 1000, i % 4);
            let Ok(Event::Request(_)) = session.receive(Message::Request(r)) else {
                panic!("queued")
            };
            session.serve(r);
            session.request(r).expect("request");
            session.receive(Message::Piece {
                piece: r.piece,
                begin: r.begin,
                data: data.clone(),
            })
        })
    });
}

criterion_group!(benches, bench);
criterion_main!(benches);

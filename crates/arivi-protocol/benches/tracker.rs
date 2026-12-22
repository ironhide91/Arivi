//! Tracker protocol speed. Pure CPU: no sockets are involved.

use std::hint::black_box;
use std::time::Duration;

use arivi_protocol::tracker::http::{announce_target, escape, parse_announce, wire};
use arivi_protocol::tracker::udp::packet;
use arivi_protocol::tracker::{
    AnnounceEvent, AnnounceRequest, AnnounceResponse, ListConfig, TrackerId, TrackerList,
    TrackerUrl,
};
use arivi_protocol::wire::PeerId;
use criterion::{Criterion, criterion_group, criterion_main};
use tokio::time::Instant;

fn bench(c: &mut Criterion) {
    let compact: Vec<u8> = (0..200u32)
        .flat_map(|i| [10, 0, (i / 256) as u8, i as u8, 0x1a, 0xe1])
        .collect();
    let mut compact_body = format!("d8:intervali900e5:peers{}:", compact.len()).into_bytes();
    compact_body.extend(&compact);
    compact_body.push(b'e');
    let mut dict_body = b"d8:intervali900e5:peersl".to_vec();
    for i in 0..200u32 {
        dict_body.extend(
            format!(
                "d2:ip{}:10.0.{}.{}4:porti6881ee",
                format!("10.0.{}.{}", i / 256, i % 256).len(),
                i / 256,
                i % 256
            )
            .into_bytes(),
        );
    }
    dict_body.extend(b"ee");

    let mut group = c.benchmark_group("announce_response_200_peers");
    group.bench_function("compact", |b| {
        b.iter(|| parse_announce(black_box(&compact_body)))
    });
    group.bench_function("dictionary_form", |b| {
        b.iter(|| parse_announce(black_box(&dict_body)))
    });
    group.finish();

    let url = TrackerUrl::parse("http://tracker.example/announce?passkey=abc").expect("url");
    let request = AnnounceRequest {
        info_hash: [0xab; 20],
        peer_id: PeerId::from_bytes([0xcd; 20]),
        port: 6881,
        uploaded: 1,
        downloaded: 2,
        left: 3,
        event: AnnounceEvent::Started,
        num_want: Some(200),
        key: 5,
        tracker_id: None,
    };
    c.bench_function("http_announce_query", |b| {
        b.iter(|| announce_target(black_box(&url), black_box(&request)))
    });
    c.bench_function("escape_20_bytes", |b| {
        b.iter(|| escape(black_box(&[0xab; 20])))
    });
    c.bench_function("tracker_url_parse", |b| {
        b.iter(|| {
            TrackerUrl::parse(black_box(
                "https://tracker.example:8443/announce?passkey=abc",
            ))
        })
    });

    let head = b"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 1234\r\nConnection: close\r\n\r\n";
    c.bench_function("http_head_parse", |b| {
        b.iter(|| wire::parse_head(black_box(head)))
    });
    let chunked = {
        let mut out = Vec::new();
        for part in compact_body.chunks(500) {
            out.extend(format!("{:x}\r\n", part.len()).into_bytes());
            out.extend(part);
            out.extend(b"\r\n");
        }
        out.extend(b"0\r\n\r\n");
        out
    };
    c.bench_function("http_chunked_decode_1.2KB", |b| {
        b.iter(|| wire::decode_chunked(black_box(&chunked), 1 << 20))
    });

    let udp = [
        1u32.to_be_bytes(),
        9u32.to_be_bytes(),
        900u32.to_be_bytes(),
        3u32.to_be_bytes(),
        4u32.to_be_bytes(),
    ]
    .concat();
    let udp = [udp, compact[..300].to_vec()].concat();
    c.bench_function("udp_announce_response_50_peers", |b| {
        b.iter(|| packet::parse_response(black_box(&udp), 9, false))
    });
    c.bench_function("udp_announce_request", |b| {
        b.iter(|| packet::announce_request(black_box(5), 9, black_box(&request)))
    });

    let now = Instant::now();
    let tiers: Vec<Vec<String>> = (0..10)
        .map(|t| {
            (0..5)
                .map(|i| format!("http://t{t}-{i}.example/announce"))
                .collect()
        })
        .collect();
    let mut list = TrackerList::new(&tiers, ListConfig::default(), now);
    list.on_success(
        TrackerId::first(),
        AnnounceEvent::Started,
        now,
        &AnnounceResponse {
            interval: Duration::from_secs(1800),
            ..AnnounceResponse::default()
        },
    );
    c.bench_function("tracker_list_select_50_trackers", |b| {
        b.iter(|| list.select(black_box(now + Duration::from_secs(10))))
    });
}

criterion_group!(benches, bench);
criterion_main!(benches);

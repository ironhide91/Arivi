//! Counts heap allocations in the tracker code. One test only: counters are process-wide.

#![forbid(unsafe_code)]

use std::hint::black_box;
use std::time::Duration;

use arivi_protocol::tracker::http::{announce_target, parse_announce, wire};
use arivi_protocol::tracker::udp::packet;
use arivi_protocol::tracker::{
    AnnounceEvent, AnnounceRequest, AnnounceResponse, ListConfig, TrackerId, TrackerList,
    TrackerUrl,
};
use arivi_protocol::wire::PeerId;
use tokio::time::Instant;

#[global_allocator]
static ALLOC: dhat::Alloc = dhat::Alloc;

fn allocations(f: impl FnOnce()) -> u64 {
    let before = dhat::HeapStats::get().total_blocks;
    f();
    dhat::HeapStats::get().total_blocks - before
}

#[test]
fn tracker_costs() {
    let _profiler = dhat::Profiler::builder().testing().build();
    let peers: Vec<u8> = (0..200u32)
        .flat_map(|i| [10, 0, (i / 256) as u8, i as u8, 0x1a, 0xe1])
        .collect();
    let mut body = format!("d8:intervali900e5:peers{}:", peers.len()).into_bytes();
    body.extend(&peers);
    body.push(b'e');

    let url = TrackerUrl::parse("http://tracker.example/announce?passkey=abc").expect("url");
    let request = AnnounceRequest {
        info_hash: [7; 20],
        peer_id: PeerId::from_bytes([8; 20]),
        port: 6881,
        uploaded: 1,
        downloaded: 2,
        left: 3,
        event: AnnounceEvent::None,
        num_want: Some(200),
        key: 5,
        tracker_id: None,
    };

    let parse = allocations(|| {
        black_box(parse_announce(black_box(&body)).expect("valid"));
    });
    let target = allocations(|| {
        black_box(announce_target(&url, &request).expect("target"));
    });
    let head_text = b"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 1234\r\nConnection: close\r\n\r\n";
    let head = allocations(|| {
        black_box(wire::parse_head(black_box(head_text)).expect("valid"));
    });

    let udp_announce = [
        1u32.to_be_bytes(),
        9u32.to_be_bytes(),
        900u32.to_be_bytes(),
        3u32.to_be_bytes(),
        4u32.to_be_bytes(),
    ]
    .concat();
    let udp_datagram = [udp_announce, peers[..6 * 50].to_vec()].concat();
    let udp_parse = allocations(|| {
        black_box(packet::parse_response(black_box(&udp_datagram), 9, false).expect("valid"));
    });
    let udp_encode = allocations(|| {
        black_box(packet::announce_request(black_box(5), 9, &request));
        black_box(packet::connect_request(9));
    });

    // Deciding what to announce, with 50 trackers in 10 tiers, when nothing is due.
    let now = Instant::now();
    let tiers: Vec<Vec<String>> = (0..10)
        .map(|t| {
            (0..5)
                .map(|i| format!("http://t{t}-{i}.example/announce"))
                .collect()
        })
        .collect();
    let mut list = TrackerList::new(&tiers, ListConfig::default(), now);
    let response = AnnounceResponse {
        interval: Duration::from_secs(1800),
        ..AnnounceResponse::default()
    };
    list.on_success(TrackerId::first(), AnnounceEvent::Started, now, &response);
    let select_idle = allocations(|| {
        black_box(list.select(black_box(now + Duration::from_secs(10))));
    });

    println!(
        "parse 200 peers: {parse} allocs; build announce query: {target}; parse HTTP head: {head}; UDP parse 50 peers: {udp_parse}; UDP encode: {udp_encode}; select when idle: {select_idle}"
    );
    assert_eq!((udp_encode, select_idle), (0, 0));
}

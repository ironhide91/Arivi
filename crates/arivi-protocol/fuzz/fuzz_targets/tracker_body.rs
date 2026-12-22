//! Everything the tracker fuzz target checks, shared with the MemorySanitizer replay binary.

use arivi_protocol::tracker::http::{parse_announce, parse_scrape, wire};
use arivi_protocol::tracker::udp::packet;
use arivi_protocol::tracker::{AnnounceEvent, AnnounceRequest, TrackerUrl, http};
use arivi_protocol::wire::PeerId;

pub fn check(data: &[u8]) {
    let [t0, t1, t2, t3, flags, rest @ ..] = data else { return };
    let tid = u32::from_be_bytes([*t0, *t1, *t2, *t3]);

    // Tracker URLs: whatever parses must be safe to put in a request line.
    let text = String::from_utf8_lossy(rest);
    if let Ok(url) = TrackerUrl::parse(&text) {
        assert!(url.path_and_query().starts_with('/'));
        assert!(url.path_and_query().bytes().all(|b| (0x21..=0x7e).contains(&b)));
        assert!(!url.host_header().contains(['\r', '\n', ' ']));
        let request = AnnounceRequest {
            info_hash: [*t0; 20],
            peer_id: PeerId::from_bytes([*t1; 20]),
            port: 1,
            uploaded: 0,
            downloaded: 0,
            left: 0,
            event: AnnounceEvent::None,
            num_want: None,
            key: tid,
            tracker_id: Some(text.chars().take(10).collect()),
        };
        if let Ok(target) = http::announce_target(&url, &request) {
            assert!(target.bytes().all(|b| (0x21..=0x7e).contains(&b)), "{target:?}");
        }
        let _ = url.scrape_url();
    }

    // Bencoded responses.
    if let Ok(response) = parse_announce(rest) {
        assert!(response.interval.as_secs() <= 7 * 24 * 3600);
        let unique: std::collections::HashSet<_> = response.peers.iter().collect();
        assert_eq!(unique.len(), response.peers.len());
        assert!(response.peers.iter().all(|p| p.port() != 0 && !p.ip().is_unspecified()));
    }
    let _ = parse_scrape(rest, &[[*t0; 20], [*t1; 20]]);

    // HTTP framing.
    if let Ok(Some((_, used))) = wire::parse_head(rest) {
        assert!(used <= rest.len());
        if let Ok(Some(body)) = wire::decode_chunked(&rest[used..], 4096) {
            assert!(body.len() <= 4096);
        }
    }
    let _ = wire::decode_chunked(rest, 4096);

    // UDP packets.
    let _ = packet::parse_response(rest, tid, flags & 1 == 1);
}

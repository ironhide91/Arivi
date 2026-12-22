//! Property tests of the tracker parsers and builders.

use std::net::{IpAddr, Ipv4Addr, Ipv6Addr, SocketAddr};

use arivi_protocol::tracker::http::{escape, parse_announce, parse_scrape, wire};
use arivi_protocol::tracker::udp::packet;
use arivi_protocol::tracker::{AnnounceEvent, AnnounceRequest, TrackerUrl};
use arivi_protocol::wire::PeerId;
use proptest::prelude::*;

fn socket_addr() -> impl Strategy<Value = SocketAddr> {
    prop_oneof![
        (1u8..=255, any::<[u8; 3]>(), 1u16..).prop_map(|(a, rest, port)| SocketAddr::new(
            IpAddr::V4(Ipv4Addr::new(a, rest[0], rest[1], rest[2])),
            port
        )),
        (1u16.., any::<[u16; 7]>(), 1u16..).prop_map(|(a, rest, port)| {
            let ip = Ipv6Addr::new(
                a, rest[0], rest[1], rest[2], rest[3], rest[4], rest[5], rest[6],
            );
            SocketAddr::new(IpAddr::V6(ip), port)
        }),
    ]
}

fn compact(peers: &[SocketAddr]) -> (Vec<u8>, Vec<u8>) {
    let (mut v4, mut v6) = (Vec::new(), Vec::new());
    for peer in peers {
        match peer.ip() {
            IpAddr::V4(ip) => v4.extend(ip.octets().into_iter().chain(peer.port().to_be_bytes())),
            IpAddr::V6(ip) => v6.extend(ip.octets().into_iter().chain(peer.port().to_be_bytes())),
        }
    }
    (v4, v6)
}

fn dedup(peers: impl Iterator<Item = SocketAddr>) -> Vec<SocketAddr> {
    let mut seen = std::collections::HashSet::new();
    peers.filter(|p| seen.insert(*p)).collect()
}

fn percent_decode(text: &str) -> Vec<u8> {
    let bytes = text.as_bytes();
    let mut out = Vec::new();
    let mut i = 0;
    while i < bytes.len() {
        if bytes[i] == b'%' {
            out.push(u8::from_str_radix(&text[i + 1..i + 3], 16).expect("hex"));
            i += 3;
        } else {
            out.push(bytes[i]);
            i += 1;
        }
    }
    out
}

proptest! {
    #[test]
    fn announce_and_scrape_parsers_never_panic(data in prop::collection::vec(any::<u8>(), 0..300)) {
        let _ = parse_announce(&data);
        let _ = parse_scrape(&data, &[[1; 20]]);
    }

    #[test]
    fn bencode_shaped_junk_never_panics(text in "d[a-z0-9:ie]{0,120}e?") {
        let _ = parse_announce(text.as_bytes());
        let _ = parse_scrape(text.as_bytes(), &[[1; 20]]);
    }

    #[test]
    fn compact_peers_round_trip(peers in prop::collection::vec(socket_addr(), 0..40)) {
        let (v4, v6) = compact(&peers);
        let mut body = format!("d8:intervali900e5:peers{}:", v4.len()).into_bytes();
        body.extend(&v4);
        body.extend(format!("6:peers6{}:", v6.len()).into_bytes());
        body.extend(&v6);
        body.push(b'e');
        let parsed = parse_announce(&body).map_err(|e| TestCaseError::fail(e.to_string()))?;
        let expected = dedup(peers.iter().copied().filter(|p| p.is_ipv4()).chain(peers.iter().copied().filter(|p| p.is_ipv6())));
        prop_assert_eq!(parsed.peers, expected);
    }

    #[test]
    fn http_head_parser_never_panics(data in prop::collection::vec(any::<u8>(), 0..400)) {
        let _ = wire::parse_head(&data);
        let _ = wire::decode_chunked(&data, 1000);
    }

    #[test]
    fn heads_built_from_parts_parse_back(status in 100u16..600, length in 0u64..1_000_000, chunked in any::<bool>(), name in "[A-Za-z-]{1,12}", value in "[a-z0-9 ]{0,20}") {
        prop_assume!(!matches!(name.to_ascii_lowercase().as_str(), "content-length" | "transfer-encoding" | "content-encoding" | "location"));
        let framing = if chunked { "Transfer-Encoding: chunked".to_owned() } else { format!("Content-Length: {length}") };
        let text = format!("HTTP/1.1 {status} X\r\n{name}: {value}\r\n{framing}\r\n\r\nrest");
        let (head, used) = wire::parse_head(text.as_bytes()).map_err(|e| TestCaseError::fail(e.to_string()))?.expect("complete");
        prop_assert_eq!(head.status, status);
        prop_assert_eq!(head.framing, if chunked { wire::Framing::Chunked } else { wire::Framing::Length(length) });
        prop_assert_eq!(&text[used..], "rest");
    }

    #[test]
    fn chunked_encoding_round_trips_and_prefixes_wait(parts in prop::collection::vec(prop::collection::vec(any::<u8>(), 1..50), 0..8)) {
        let mut encoded = Vec::new();
        for part in &parts {
            encoded.extend(format!("{:x}\r\n", part.len()).into_bytes());
            encoded.extend(part);
            encoded.extend(b"\r\n");
        }
        encoded.extend(b"0\r\n\r\n");
        let whole: Vec<u8> = parts.concat();
        prop_assert_eq!(wire::decode_chunked(&encoded, 100_000).expect("valid"), Some(whole));
        for cut in 0..encoded.len() {
            prop_assert!(matches!(wire::decode_chunked(&encoded[..cut], 100_000), Ok(None)), "cut {}", cut);
        }
    }

    #[test]
    fn udp_parser_never_panics(data in prop::collection::vec(any::<u8>(), 0..200), tid in any::<u32>(), v6 in any::<bool>()) {
        let _ = packet::parse_response(&data, tid, v6);
    }

    #[test]
    fn udp_announce_response_round_trips(peers in prop::collection::vec(socket_addr(), 0..30), interval in any::<u32>(), seeders in any::<u32>(), leechers in any::<u32>(), tid in any::<u32>(), v6 in any::<bool>()) {
        let peers: Vec<_> = peers.into_iter().filter(|p| p.is_ipv6() == v6).collect();
        let mut datagram = [1u32.to_be_bytes(), tid.to_be_bytes(), interval.to_be_bytes(), leechers.to_be_bytes(), seeders.to_be_bytes()].concat();
        let (v4_bytes, v6_bytes) = compact(&peers);
        datagram.extend(if v6 { v6_bytes } else { v4_bytes });
        let Ok(Some(packet::Response::Announce(r))) = packet::parse_response(&datagram, tid, v6) else { return Err(TestCaseError::fail("not an announce")) };
        prop_assert_eq!((r.seeders, r.leechers), (Some(seeders), Some(leechers)));
        prop_assert_eq!(r.interval.as_secs(), u64::from(interval).min(7 * 24 * 3600));
        prop_assert_eq!(r.peers, dedup(peers.into_iter()));
        // a different transaction is never ours
        prop_assert_eq!(packet::parse_response(&datagram, tid.wrapping_add(1), v6).ok().flatten(), None);
    }

    #[test]
    fn udp_announce_request_fields_land_where_bep15_says(info_hash in any::<[u8; 20]>(), id in any::<[u8; 20]>(), port in any::<u16>(), up in any::<u64>(), down in any::<u64>(), left in any::<u64>(), key in any::<u32>(), want in prop::option::of(any::<u32>()), conn in any::<i64>(), tid in any::<u32>()) {
        let request = AnnounceRequest { info_hash, peer_id: PeerId::from_bytes(id), port, uploaded: up, downloaded: down, left, event: AnnounceEvent::Completed, num_want: want, key, tracker_id: None };
        let p = packet::announce_request(conn, tid, &request);
        prop_assert_eq!(&p[..8], &conn.to_be_bytes()[..]);
        prop_assert_eq!(&p[12..16], &tid.to_be_bytes()[..]);
        prop_assert_eq!((&p[16..36], &p[36..56]), (&info_hash[..], &id[..]));
        prop_assert_eq!(u64::from_be_bytes(p[56..64].try_into().expect("8")), down);
        prop_assert_eq!(u64::from_be_bytes(p[64..72].try_into().expect("8")), left);
        prop_assert_eq!(u64::from_be_bytes(p[72..80].try_into().expect("8")), up);
        prop_assert_eq!(&p[80..84], &1u32.to_be_bytes()[..]);
        prop_assert_eq!(&p[88..92], &key.to_be_bytes()[..]);
        prop_assert_eq!(&p[96..], &port.to_be_bytes()[..]);
    }

    #[test]
    fn url_parsing_never_panics_and_is_idempotent(text in "\\PC{0,60}|(http|https|udp)://[a-z0-9.:\\[\\]@-]{0,20}[/?#a-z0-9=&%.]{0,30}") {
        if let Ok(url) = TrackerUrl::parse(&text) {
            prop_assert!(url.path_and_query().starts_with('/'));
            prop_assert!(!url.host().is_empty() && url.port() != 0);
            prop_assert!(url.path_and_query().bytes().all(|b| (0x21..=0x7e).contains(&b)), "no whitespace or control characters can reach the request line");
            prop_assert!(!url.host_header().contains(['\r', '\n', ' ']));
            let again = TrackerUrl::parse(url.as_str()).map_err(|e| TestCaseError::fail(e.to_string()))?;
            prop_assert_eq!(again, url);
        }
    }

    #[test]
    fn escaping_is_reversible_and_safe(bytes in prop::collection::vec(any::<u8>(), 0..60)) {
        let text = escape(&bytes);
        prop_assert!(text.bytes().all(|b| b.is_ascii_alphanumeric() || b"-._~%".contains(&b)));
        prop_assert_eq!(percent_decode(&text), bytes);
    }
}

//! Property tests for magnet links.

use std::net::{IpAddr, Ipv4Addr, Ipv6Addr, SocketAddr};

use arivi_core::{InfoHash, InfoHashV1, InfoHashV2};
use arivi_protocol::magnet::MagnetLink;
use proptest::prelude::*;

fn info_hash() -> impl Strategy<Value = InfoHash> {
    (any::<[u8; 20]>(), any::<[u8; 32]>(), 0..3).prop_map(|(a, b, kind)| {
        let (v1, v2) = (InfoHashV1::from_bytes(a), InfoHashV2::from_bytes(b));
        match kind {
            0 => InfoHash::V1(v1),
            1 => InfoHash::V2(v2),
            _ => InfoHash::Hybrid { v1, v2 },
        }
    })
}

fn peer() -> impl Strategy<Value = SocketAddr> {
    prop_oneof![
        (any::<[u8; 4]>(), any::<u16>())
            .prop_map(|(ip, port)| SocketAddr::new(IpAddr::V4(Ipv4Addr::from(ip)), port)),
        (any::<[u16; 8]>(), any::<u16>())
            .prop_map(|(ip, port)| SocketAddr::new(IpAddr::V6(Ipv6Addr::from(ip)), port)),
    ]
}

fn link() -> impl Strategy<Value = MagnetLink> {
    (
        info_hash(),
        prop::option::of(any::<String>()),
        prop::collection::vec("(http|https|udp)://[ -~é]{1,20}", 0..4),
        prop::collection::vec("[ -~é]{1,20}", 0..3),
        prop::collection::vec(peer(), 0..3),
        prop::option::of(prop::collection::vec((0u32..1000, 0u32..50), 0..5)),
    )
        .prop_map(
            |(info_hash, display_name, trackers, web_seeds, peers, selected)| MagnetLink {
                info_hash,
                display_name,
                trackers,
                web_seeds,
                peers,
                selected_files: selected
                    .map(|v| v.into_iter().map(|(s, len)| s..=s + len).collect()),
            },
        )
}

proptest! {
    #[test]
    fn display_then_parse_round_trips(link in link()) {
        let text = link.to_string();
        prop_assert_eq!(MagnetLink::parse(&text), Ok(link));
    }

    #[test]
    fn arbitrary_text_never_panics(text in any::<String>()) {
        let _ = MagnetLink::parse(&text);
    }

    #[test]
    fn grammar_shaped_text_never_panics(text in "magnet:\\?[a-z.0-9=&%:+,-]{0,200}") {
        let _ = MagnetLink::parse(&text);
    }
}

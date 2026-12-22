//! Arivi against the third-party `bittorrent-tracker` server. Ignored by default because it
//! needs that server; run `tools/reference_tracker.sh`.

use std::net::SocketAddr;
use std::time::Duration;

use arivi_protocol::tracker::{
    AnnounceEvent, AnnounceRequest, HttpConfig, TrackerClients, TrackerTransport, TrackerUrl,
    UdpConfig, random_u32,
};
use arivi_protocol::wire::PeerId;

fn port() -> u16 {
    std::env::var("ARIVI_REFERENCE_TRACKER_PORT")
        .expect("run tools/reference_tracker.sh")
        .parse()
        .expect("port")
}

fn peer(
    tag: u8,
    listen_port: u16,
    info_hash: [u8; 20],
    left: u64,
    event: AnnounceEvent,
) -> AnnounceRequest {
    AnnounceRequest {
        info_hash,
        peer_id: PeerId::from_bytes([
            b'-', b'A', b'R', b'0', b'1', b'0', b'0', b'-', tag, tag, tag, tag, tag, tag, tag, tag,
            tag, tag, tag, tag,
        ]),
        port: listen_port,
        uploaded: 0,
        downloaded: 0,
        left,
        event,
        num_want: Some(50),
        key: random_u32().expect("random"),
        tracker_id: None,
    }
}

async fn full_conversation(announce_url: &str) {
    let clients = TrackerClients::new(
        HttpConfig::default(),
        UdpConfig {
            timeout: Duration::from_secs(10),
            ..UdpConfig::default()
        },
    )
    .expect("clients");
    let url = TrackerUrl::parse(announce_url).expect("url");
    let mut info_hash = [0u8; 20];
    for chunk in info_hash.chunks_mut(4) {
        chunk.copy_from_slice(&random_u32().expect("random").to_be_bytes());
    }
    let expect_peer = |peers: &[SocketAddr], port: u16| {
        peers
            .iter()
            .any(|p| p.port() == port && p.ip().to_canonical().is_loopback())
    };

    // A downloads, B seeds. B hears about A, A about B.
    let a = clients
        .announce(
            &url,
            &peer(b'a', 7001, info_hash, 1000, AnnounceEvent::Started),
        )
        .await
        .expect("A announces");
    // This tracker also returns the announcing peer itself; clients drop their own address when
    // connecting (the handshake shows our own peer id). So look at the others only.
    assert!(
        a.peers.iter().all(|p| p.port() == 7001),
        "nobody else yet: {:?}",
        a.peers
    );
    assert!(a.interval >= Duration::from_secs(1));
    let b = clients
        .announce(
            &url,
            &peer(b'b', 7002, info_hash, 0, AnnounceEvent::Started),
        )
        .await
        .expect("B announces");
    assert!(
        expect_peer(&b.peers, 7001),
        "B should be told about A: {:?}",
        b.peers
    );
    let a_again = clients
        .announce(&url, &peer(b'a', 7001, info_hash, 900, AnnounceEvent::None))
        .await
        .expect("A again");
    assert!(
        expect_peer(&a_again.peers, 7002),
        "A should be told about B: {:?}",
        a_again.peers
    );
    println!(
        "{announce_url}: interval {:?}, seeders {:?}, leechers {:?}",
        b.interval, b.seeders, b.leechers
    );
    assert_eq!((a_again.seeders, a_again.leechers), (Some(1), Some(1)));

    // Scrape agrees with the announces.
    let counts = clients.scrape(&url, &[info_hash]).await.expect("scrape");
    assert_eq!((counts[0].seeders, counts[0].leechers), (1, 1));

    // A finishes: becomes a seeder and the download is counted.
    clients
        .announce(
            &url,
            &peer(b'a', 7001, info_hash, 0, AnnounceEvent::Completed),
        )
        .await
        .expect("completed");
    let counts = clients.scrape(&url, &[info_hash]).await.expect("scrape");
    // (This tracker also counts a peer that *starts* as a seeder as a completed download, so
    // only a lower bound is meaningful for `completed`.)
    assert_eq!((counts[0].seeders, counts[0].leechers), (2, 0));
    assert!(counts[0].completed >= 1);

    // A leaves: B no longer hears about it.
    clients
        .announce(
            &url,
            &peer(b'a', 7001, info_hash, 0, AnnounceEvent::Stopped),
        )
        .await
        .expect("stopped");
    let b_again = clients
        .announce(&url, &peer(b'b', 7002, info_hash, 0, AnnounceEvent::None))
        .await
        .expect("B again");
    assert!(
        !expect_peer(&b_again.peers, 7001),
        "A stopped: {:?}",
        b_again.peers
    );
    clients
        .announce(
            &url,
            &peer(b'b', 7002, info_hash, 0, AnnounceEvent::Stopped),
        )
        .await
        .expect("B stops");
}

#[tokio::test]
#[ignore = "needs the reference tracker; run tools/reference_tracker.sh"]
async fn http_against_the_reference_tracker() {
    full_conversation(&format!("http://127.0.0.1:{}/announce", port())).await;
}

#[tokio::test]
#[ignore = "needs the reference tracker; run tools/reference_tracker.sh"]
async fn udp_against_the_reference_tracker() {
    full_conversation(&format!("udp://127.0.0.1:{}", port())).await;
}

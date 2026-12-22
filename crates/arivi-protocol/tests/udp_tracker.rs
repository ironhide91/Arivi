//! The UDP tracker client against controlled local servers.

mod support;

use std::net::SocketAddr;
use std::sync::Arc;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::Duration;

use arivi_protocol::tracker::{AnnounceEvent, TrackerError, TrackerUrl, UdpClient, UdpConfig};
use support::{CONNECTION_ID, UdpMock, request, respond_udp, udp_error, well_behaved};
use tokio::net::UdpSocket;

fn fast_client() -> UdpClient {
    UdpClient::new(UdpConfig {
        initial_timeout: Duration::from_millis(100),
        max_attempts: 4,
        timeout: Duration::from_secs(5),
    })
}

fn url(mock: &UdpMock) -> TrackerUrl {
    TrackerUrl::parse(&mock.url()).expect("url")
}

fn peers() -> Vec<SocketAddr> {
    vec![
        "10.0.0.1:6881".parse().expect("addr"),
        "10.0.0.2:51413".parse().expect("addr"),
    ]
}

#[tokio::test]
async fn announce_sends_exactly_the_bytes_bep15_specifies() {
    let mock = UdpMock::start("127.0.0.1:0", well_behaved(peers()))
        .await
        .expect("bind");
    let response = fast_client()
        .announce(&url(&mock), &request(AnnounceEvent::Started))
        .await
        .expect("announce");
    assert_eq!(response.peers, peers());
    assert_eq!(
        (response.interval, response.seeders, response.leechers),
        (Duration::from_secs(900), Some(5), Some(2))
    );

    let datagrams = mock.datagrams();
    assert_eq!(datagrams.len(), 2, "connect, then announce");
    let connect = &datagrams[0];
    assert_eq!(connect.len(), 16);
    assert_eq!(
        connect[..12],
        [0, 0, 4, 0x17, 0x27, 0x10, 0x19, 0x80, 0, 0, 0, 0]
    );
    let announce = &datagrams[1];
    assert_eq!(announce.len(), 98);
    assert_eq!(
        announce[..8],
        CONNECTION_ID.to_be_bytes(),
        "uses the connection id it was given"
    );
    assert_eq!(announce[8..12], [0, 0, 0, 1]);
    assert_eq!(announce[16..36], request(AnnounceEvent::None).info_hash);
    assert_eq!(announce[36..56], *b"-AR0100-abcdefghijkl");
    assert_eq!(
        u64::from_be_bytes(announce[56..64].try_into().expect("8")),
        20,
        "downloaded"
    );
    assert_eq!(
        u64::from_be_bytes(announce[64..72].try_into().expect("8")),
        30,
        "left"
    );
    assert_eq!(
        u64::from_be_bytes(announce[72..80].try_into().expect("8")),
        10,
        "uploaded"
    );
    assert_eq!(announce[80..84], [0, 0, 0, 2], "started");
    assert_eq!(announce[88..92], 0xcafe_f00du32.to_be_bytes());
    assert_eq!(announce[92..96], 50i32.to_be_bytes());
    assert_eq!(announce[96..], 6881u16.to_be_bytes());
}

#[tokio::test]
async fn scrape() {
    let mock = UdpMock::start("127.0.0.1:0", well_behaved(vec![]))
        .await
        .expect("bind");
    let hashes = [[1u8; 20], [2u8; 20]];
    let entries = fast_client()
        .scrape(&url(&mock), &hashes)
        .await
        .expect("scrape");
    assert_eq!(entries.len(), 2);
    assert_eq!(
        (
            entries[0].seeders,
            entries[0].completed,
            entries[0].leechers
        ),
        (5, 9, 2)
    );
    assert_eq!(entries[1].info_hash, [2; 20]);
}

#[tokio::test]
async fn lost_packets_are_resent() {
    // The tracker ignores the first two datagrams, whatever they are.
    let mock = UdpMock::start(
        "127.0.0.1:0",
        Box::new(|d, _, n| {
            if n < 2 {
                vec![]
            } else {
                respond_udp(d, &[]).into_iter().collect()
            }
        }),
    )
    .await
    .expect("bind");
    let started = std::time::Instant::now();
    fast_client()
        .announce(&url(&mock), &request(AnnounceEvent::None))
        .await
        .expect("announce after resends");
    // 100 ms, then 200 ms of waiting for the lost connect packets
    assert!(started.elapsed() >= Duration::from_millis(300));
    let connects = mock.datagrams().iter().filter(|d| d.len() == 16).count();
    assert_eq!(connects, 3, "one original and two resends of connect");
    // resends reuse the transaction id
    let tids: Vec<_> = mock
        .datagrams()
        .iter()
        .filter(|d| d.len() == 16)
        .map(|d| d[12..16].to_vec())
        .collect();
    assert!(tids.windows(2).all(|w| w[0] == w[1]));
}

#[tokio::test]
async fn a_silent_tracker_times_out_in_bounded_time() {
    let mock = UdpMock::start("127.0.0.1:0", Box::new(|_, _, _| vec![]))
        .await
        .expect("bind");
    let client = UdpClient::new(UdpConfig {
        initial_timeout: Duration::from_millis(50),
        max_attempts: 3,
        timeout: Duration::from_secs(2),
    });
    let started = std::time::Instant::now();
    let result = client
        .announce(&url(&mock), &request(AnnounceEvent::None))
        .await;
    assert!(matches!(result, Err(TrackerError::Timeout)), "{result:?}");
    assert!(
        started.elapsed() < Duration::from_secs(1),
        "50 + 100 + 200 ms of waiting"
    );
    assert_eq!(mock.datagrams().len(), 3);
    // the overall deadline also applies when the resend schedule would take longer
    let slow = UdpClient::new(UdpConfig {
        initial_timeout: Duration::from_secs(10),
        max_attempts: 8,
        timeout: Duration::from_millis(200),
    });
    let started = std::time::Instant::now();
    assert!(matches!(
        slow.announce(&url(&mock), &request(AnnounceEvent::None))
            .await,
        Err(TrackerError::Timeout)
    ));
    assert!(started.elapsed() < Duration::from_secs(1));
}

#[tokio::test]
async fn trackers_errors_are_reported_without_retrying() {
    let mock = UdpMock::start(
        "127.0.0.1:0",
        Box::new(|d, _, _| vec![udp_error(&d[12..16], "info hash not allowed")]),
    )
    .await
    .expect("bind");
    let result = fast_client()
        .announce(&url(&mock), &request(AnnounceEvent::None))
        .await;
    assert!(matches!(result, Err(TrackerError::Failure(m)) if m == "info hash not allowed"));
    assert_eq!(mock.datagrams().len(), 1);
}

#[tokio::test]
async fn noise_and_forgeries_are_ignored() {
    // Before the real answer the mock sends garbage, a reply with the wrong transaction id,
    // and a perfect-looking reply from a different socket (a spoofer who learned our port).
    let spoofer = Arc::new(UdpSocket::bind("127.0.0.1:0").await.expect("bind"));
    let spoof_socket = Arc::clone(&spoofer);
    let handler: Box<support::UdpHandler> = Box::new(move |d, from, _| {
        if let Some(real) = respond_udp(d, &[]) {
            let forged = [
                real[..8].to_vec(),
                0x6666_6666_6666_6666i64.to_be_bytes().to_vec(),
            ]
            .concat();
            let sock = Arc::clone(&spoof_socket);
            tokio::spawn(async move {
                let _ = sock.send_to(&forged, from).await;
            });
            let wrong_tid = [
                real[..4].to_vec(),
                vec![0xde, 0xad, 0xbe, 0xef],
                real[8..].to_vec(),
            ]
            .concat();
            return vec![vec![1, 2, 3], wrong_tid, real];
        }
        vec![]
    });
    let mock = UdpMock::start("127.0.0.1:0", handler).await.expect("bind");
    let response = fast_client()
        .announce(&url(&mock), &request(AnnounceEvent::None))
        .await
        .expect("the real answer wins");
    assert!(response.peers.is_empty());
    // the forged connection id (0x6666...) was never used
    assert!(
        mock.datagrams()
            .iter()
            .all(|d| d.len() != 98 || d[..8] == CONNECTION_ID.to_be_bytes())
    );
}

#[tokio::test]
async fn malformed_answers_to_our_transaction_fail_cleanly() {
    let counter = Arc::new(AtomicUsize::new(0));
    let seen = Arc::clone(&counter);
    let mock = UdpMock::start(
        "127.0.0.1:0",
        Box::new(move |d, _, _| {
            seen.fetch_add(1, Ordering::SeqCst);
            // a valid connect reply, then an announce reply with 5 bytes of "peer"
            if d.len() == 16 {
                return respond_udp(d, &[]).into_iter().collect();
            }
            let mut reply = [1u32.to_be_bytes().as_slice(), &d[12..16], &[0; 12]].concat();
            reply.extend([1, 2, 3, 4, 5]);
            vec![reply]
        }),
    )
    .await
    .expect("bind");
    let result = fast_client()
        .announce(&url(&mock), &request(AnnounceEvent::None))
        .await;
    assert!(
        matches!(result, Err(TrackerError::InvalidResponse(_))),
        "{result:?}"
    );
    assert_eq!(counter.load(Ordering::SeqCst), 2);
}

#[tokio::test]
async fn ipv6_trackers_use_18_byte_peers() {
    let peers: Vec<SocketAddr> = vec!["[2001:db8::1]:6881".parse().expect("addr")];
    let Some(mock) = UdpMock::start("[::1]:0", well_behaved(peers.clone())).await else {
        eprintln!("no IPv6 loopback here; skipping");
        return;
    };
    let response = fast_client()
        .announce(&url(&mock), &request(AnnounceEvent::None))
        .await
        .expect("announce");
    assert_eq!(response.peers, peers);
}

#[tokio::test]
async fn many_announces_at_once_do_not_confuse_each_other() {
    let mock = UdpMock::start("127.0.0.1:0", well_behaved(peers()))
        .await
        .expect("bind");
    let (client, tracker) = (Arc::new(fast_client()), url(&mock));
    let tasks: Vec<_> = (0..40)
        .map(|_| {
            let (client, tracker) = (Arc::clone(&client), tracker.clone());
            tokio::spawn(async move {
                client
                    .announce(&tracker, &request(AnnounceEvent::None))
                    .await
                    .map(|r| r.peers.len())
            })
        })
        .collect();
    for task in tasks {
        assert_eq!(task.await.expect("task").expect("announce"), 2);
    }
}

#[tokio::test]
async fn unresolvable_hosts_fail_fast() {
    let result = fast_client()
        .announce(
            &TrackerUrl::parse("udp://no-such-host.invalid:80/announce").expect("url"),
            &request(AnnounceEvent::None),
        )
        .await;
    assert!(
        matches!(
            result,
            Err(TrackerError::Resolve(_) | TrackerError::Timeout)
        ),
        "{result:?}"
    );
}

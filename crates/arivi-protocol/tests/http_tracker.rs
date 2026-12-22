//! The HTTP tracker client against controlled local servers.

mod support;

use std::net::SocketAddr;
use std::sync::Arc;
use std::time::Duration;

use arivi_protocol::tracker::{
    AnnounceEvent, HttpConfig, TrackerClients, TrackerError, TrackerTransport, TrackerUrl,
    UdpConfig,
};
use support::{MockHttp, Reply, announce_body, failure_body, request};

fn clients(configure: impl FnOnce(&mut HttpConfig)) -> TrackerClients {
    let mut http = HttpConfig {
        timeout: Duration::from_secs(5),
        ..HttpConfig::default()
    };
    configure(&mut http);
    TrackerClients::new(http, UdpConfig::default()).expect("clients")
}

fn peers() -> Vec<SocketAddr> {
    vec![
        "10.0.0.1:6881".parse().expect("addr"),
        "[2001:db8::2]:51413".parse().expect("addr"),
    ]
}

async fn announce(
    clients: &TrackerClients,
    url: &str,
) -> Result<arivi_protocol::tracker::AnnounceResponse, TrackerError> {
    clients
        .announce(
            &TrackerUrl::parse(url).expect("url"),
            &request(AnnounceEvent::Started),
        )
        .await
}

#[tokio::test]
async fn announce_request_is_exactly_what_trackers_expect() {
    let server = MockHttp::start(|_, _| Reply::Body(announce_body(900, &peers()))).await;
    let response = announce(&clients(|_| {}), &server.url("/announce?passkey=abc"))
        .await
        .expect("announce");
    assert_eq!(response.peers, peers());
    assert_eq!(
        (response.interval, response.seeders, response.leechers),
        (Duration::from_secs(900), Some(5), Some(2))
    );

    let head = server.first_request();
    let mut lines = head.split("\r\n");
    assert_eq!(
        lines.next(),
        Some(
            "GET /announce?passkey=abc&info_hash=%124Vx%9A%BC%DE%F0%11%223DUfw%88%99%AA%BB%CC&peer_id=-AR0100-abcdefghijkl&port=6881\
             &uploaded=10&downloaded=20&left=30&key=CAFEF00D&event=started&numwant=50&compact=1&no_peer_id=1 HTTP/1.1"
        )
    );
    let headers: Vec<&str> = lines.take_while(|l| !l.is_empty()).collect();
    assert!(headers.contains(&format!("Host: {}", server.addr).as_str()));
    assert!(headers.contains(&concat!("User-Agent: Arivi/", env!("CARGO_PKG_VERSION"))));
    assert!(
        headers.contains(&"Accept-Encoding: identity") && headers.contains(&"Connection: close")
    );
}

#[tokio::test]
async fn body_framings() {
    let body = announce_body(60, &peers());
    let tiny_chunks: Vec<Vec<u8>> = body.chunks(3).map(<[u8]>::to_vec).collect();
    let (b1, b2) = (body.clone(), body.clone());
    let server = MockHttp::start(move |target, _| match target {
        "/chunked" => Reply::Chunked(tiny_chunks.clone()),
        "/close" => Reply::UntilClose(b1.clone()),
        _ => Reply::Body(b2.clone()),
    })
    .await;
    for path in ["/chunked", "/close", "/length"] {
        let r = announce(&clients(|_| {}), &server.url(path))
            .await
            .unwrap_or_else(|e| panic!("{path}: {e}"));
        assert_eq!(r.peers, peers(), "{path}");
    }
}

#[tokio::test]
async fn tracker_failures_and_http_errors() {
    let server = MockHttp::start(|target, _| match target {
        "/refuse" => Reply::Body(failure_body("torrent not registered")),
        "/missing" => Reply::Status(404),
        "/broken" => Reply::Status(503),
        _ => Reply::Body(b"<html>captive portal</html>".to_vec()),
    })
    .await;
    let c = clients(|_| {});
    assert!(
        matches!(announce(&c, &server.url("/refuse")).await, Err(TrackerError::Failure(m)) if m == "torrent not registered")
    );
    assert!(matches!(
        announce(&c, &server.url("/missing")).await,
        Err(TrackerError::HttpStatus(404))
    ));
    assert!(matches!(
        announce(&c, &server.url("/broken")).await,
        Err(TrackerError::HttpStatus(503))
    ));
    assert!(matches!(
        announce(&c, &server.url("/html")).await,
        Err(TrackerError::InvalidResponse(_))
    ));
}

#[tokio::test]
async fn redirects() {
    let target = MockHttp::start(|_, _| Reply::Body(announce_body(60, &peers()))).await;
    let final_url = target.url("/final");
    let server = MockHttp::start(move |path, _| match path {
        p if p.starts_with("/relative") => Reply::Redirect(302, "/landed".into()),
        p if p.starts_with("/landed") => Reply::Body(announce_body(60, &[])),
        p if p.starts_with("/absolute") => Reply::Redirect(307, final_url.clone()),
        p if p.starts_with("/loop") => Reply::Redirect(301, "/loop".into()),
        _ => Reply::Redirect(302, String::new()),
    })
    .await;
    let c = clients(|_| {});
    assert!(
        announce(&c, &server.url("/relative"))
            .await
            .expect("relative")
            .peers
            .is_empty()
    );
    assert_eq!(
        announce(&c, &server.url("/absolute"))
            .await
            .expect("absolute")
            .peers,
        peers()
    );
    assert!(matches!(
        announce(&c, &server.url("/loop")).await,
        Err(TrackerError::TooManyRedirects)
    ));
    assert!(matches!(
        announce(&c, &server.url("/empty-location")).await,
        Err(TrackerError::InvalidUrl(_) | TrackerError::InvalidResponse(_))
    ));
    assert_eq!(
        server.request_count(),
        2 + 1 + 6 + 1,
        "one hop, one hop, the loop (1 + 5 redirects), the bad one"
    );
}

#[tokio::test]
async fn size_limits() {
    let big = vec![b'a'; 5000];
    let (b1, b2) = (big.clone(), big);
    let server = MockHttp::start(move |target, _| match target {
        "/declared" => Reply::Body(b1.clone()),
        "/undeclared" => Reply::UntilClose(b2.clone()),
        _ => Reply::Chunked(vec![vec![b'a'; 3000], vec![b'a'; 3000]]),
    })
    .await;
    let c = clients(|h| h.max_body = 4096);
    for path in ["/declared", "/undeclared", "/chunked"] {
        assert!(
            matches!(
                announce(&c, &server.url(path)).await,
                Err(TrackerError::TooLarge)
            ),
            "{path}"
        );
    }
}

#[tokio::test]
async fn malformed_and_truncated_responses() {
    let server = MockHttp::start(|target, _| match target {
        "/garbage" => Reply::Raw(b"\x00\x01\x02not http at all\r\n\r\n".to_vec()),
        "/empty" => Reply::Close,
        "/short-body" => Reply::Raw(b"HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\nde".to_vec()),
        "/gzip" => Reply::Raw(
            b"HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nContent-Length: 0\r\n\r\n".to_vec(),
        ),
        "/chunk-cut" => {
            Reply::Raw(b"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhel".to_vec())
        }
        _ => Reply::Raw(b"HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nde".to_vec()),
    })
    .await;
    let c = clients(|_| {});
    for path in ["/garbage", "/empty", "/short-body", "/chunk-cut"] {
        assert!(
            matches!(
                announce(&c, &server.url(path)).await,
                Err(TrackerError::InvalidResponse(_) | TrackerError::Io(_))
            ),
            "{path}"
        );
    }
    assert!(matches!(
        announce(&c, &server.url("/gzip")).await,
        Err(TrackerError::Unsupported(_))
    ));
}

#[tokio::test]
async fn timeouts() {
    let body = announce_body(60, &[]);
    let server = MockHttp::start(move |target, _| match target {
        "/stall" => Reply::Stall,
        "/slow" => Reply::Dribble {
            body: body.clone(),
            step: 8,
            pause: Duration::from_millis(150),
        },
        _ => Reply::Dribble {
            body: body.clone(),
            step: 1024,
            pause: Duration::from_millis(1),
        },
    })
    .await;
    let c = clients(|h| h.timeout = Duration::from_millis(500));
    let started = std::time::Instant::now();
    assert!(matches!(
        announce(&c, &server.url("/stall")).await,
        Err(TrackerError::Timeout)
    ));
    assert!(matches!(
        announce(&c, &server.url("/slow")).await,
        Err(TrackerError::Timeout)
    ));
    assert!(started.elapsed() < Duration::from_secs(2));
    assert!(announce(&c, &server.url("/quick")).await.is_ok());
}

#[tokio::test]
async fn names_that_resolve_to_private_addresses_are_refused_but_ip_literals_are_fine() {
    let server = MockHttp::start(|_, _| Reply::Body(announce_body(60, &[]))).await;
    let by_name = format!("http://localhost:{}/announce", server.addr.port());
    assert!(matches!(
        announce(&clients(|_| {}), &by_name).await,
        Err(TrackerError::PrivateAddress(_))
    ));
    assert_eq!(server.request_count(), 0, "nothing was sent");
    assert!(
        announce(&clients(|h| h.allow_private_resolution = true), &by_name)
            .await
            .is_ok()
    );
    assert!(
        announce(&clients(|_| {}), &server.url("/announce"))
            .await
            .is_ok(),
        "an explicit IP address is the user's choice"
    );
}

#[tokio::test]
async fn a_redirect_cannot_lead_a_public_name_to_the_local_network() {
    // Pretend the first hop is a name: the redirect target is a loopback literal, which is
    // allowed only because the *original* host was an address too. Here the original is a name.
    let target = MockHttp::start(|_, _| Reply::Body(announce_body(60, &[]))).await;
    let location = target.url("/x");
    let server = MockHttp::start(move |_, _| Reply::Redirect(302, location.clone())).await;
    let via_name = format!("http://localhost:{}/announce", server.addr.port());
    let c = clients(|h| h.allow_private_resolution = false);
    assert!(matches!(
        announce(&c, &via_name).await,
        Err(TrackerError::PrivateAddress(_))
    ));
}

#[tokio::test]
async fn urls_that_try_to_set_announce_parameters_are_refused_before_connecting() {
    let server = MockHttp::start(|_, _| Reply::Body(announce_body(60, &[]))).await;
    let result = announce(&clients(|_| {}), &server.url("/announce?left=0")).await;
    assert!(matches!(result, Err(TrackerError::InvalidUrl(_))));
    assert_eq!(server.request_count(), 0);
}

#[tokio::test]
async fn scrape_over_http() {
    let hash = request(AnnounceEvent::None).info_hash;
    let mut body = b"d5:filesd20:".to_vec();
    body.extend_from_slice(&hash);
    body.extend_from_slice(b"d8:completei12e10:downloadedi99e10:incompletei3eeee");
    let server = MockHttp::start(move |_, _| Reply::Body(body.clone())).await;
    let entries = clients(|_| {})
        .scrape(
            &TrackerUrl::parse(&server.url("/announce")).expect("url"),
            &[hash],
        )
        .await
        .expect("scrape");
    assert_eq!(
        (
            entries[0].seeders,
            entries[0].leechers,
            entries[0].completed
        ),
        (12, 3, 99)
    );
    assert!(
        server
            .first_request()
            .starts_with("GET /scrape?info_hash=%124Vx"),
        "{}",
        server.first_request()
    );
    let no_scrape = clients(|_| {})
        .scrape(
            &TrackerUrl::parse(&server.url("/tracker")).expect("url"),
            &[hash],
        )
        .await;
    assert!(matches!(no_scrape, Err(TrackerError::Unsupported(_))));
}

#[tokio::test]
async fn many_announces_at_once() {
    let server = MockHttp::start(|_, _| Reply::Body(announce_body(60, &peers()))).await;
    let c = Arc::new(clients(|_| {}));
    let url = server.url("/announce");
    let tasks: Vec<_> = (0..50)
        .map(|_| {
            let (c, url) = (Arc::clone(&c), url.clone());
            tokio::spawn(async move { announce(&c, &url).await.map(|r| r.peers.len()) })
        })
        .collect();
    for task in tasks {
        assert_eq!(task.await.expect("task").expect("announce"), 2);
    }
    assert_eq!(server.request_count(), 50);
}

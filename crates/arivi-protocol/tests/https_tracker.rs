//! HTTPS trackers: a real TLS handshake with a throwaway certificate.

mod support;

use std::net::SocketAddr;
use std::sync::Arc;
use std::time::Duration;

use arivi_protocol::tracker::{
    AnnounceEvent, HttpClient, HttpConfig, TrackerClients, TrackerError, TrackerTransport,
    TrackerUrl, UdpClient,
};
use support::{announce_body, request};
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpListener;
use tokio_rustls::TlsAcceptor;
use tokio_rustls::rustls::pki_types::{PrivateKeyDer, PrivatePkcs8KeyDer};
use tokio_rustls::rustls::{ClientConfig, RootCertStore, ServerConfig};

#[allow(deprecated)]
fn provider() -> Arc<tokio_rustls::rustls::crypto::CryptoProvider> {
    Arc::new(tokio_rustls::rustls::crypto::ring::default_provider())
}

/// Starts an HTTPS tracker with a fresh self-signed certificate for `names`, and
/// returns its address and a client configuration that trusts exactly that certificate.
async fn https_tracker(names: &[&str], body: Vec<u8>) -> (SocketAddr, Arc<ClientConfig>) {
    let certified = rcgen::generate_simple_self_signed(
        names.iter().map(|n| (*n).to_owned()).collect::<Vec<_>>(),
    )
    .expect("certificate");
    let cert = certified.cert.der().clone();
    let key = PrivateKeyDer::Pkcs8(PrivatePkcs8KeyDer::from(
        certified.signing_key.serialize_der(),
    ));
    let server = ServerConfig::builder_with_provider(provider())
        .with_safe_default_protocol_versions()
        .expect("versions")
        .with_no_client_auth()
        .with_single_cert(vec![cert.clone()], key)
        .expect("server config");
    let acceptor = TlsAcceptor::from(Arc::new(server));
    let listener = TcpListener::bind("127.0.0.1:0").await.expect("bind");
    let addr = listener.local_addr().expect("addr");
    tokio::spawn(async move {
        loop {
            let Ok((tcp, _)) = listener.accept().await else {
                return;
            };
            let (acceptor, body) = (acceptor.clone(), body.clone());
            tokio::spawn(async move {
                let Ok(mut stream) = acceptor.accept(tcp).await else {
                    return;
                };
                let mut head = Vec::new();
                let mut chunk = [0u8; 1024];
                while !head.windows(4).any(|w| w == b"\r\n\r\n") {
                    match stream.read(&mut chunk).await {
                        Ok(0) | Err(_) => return,
                        Ok(n) => head.extend_from_slice(&chunk[..n]),
                    }
                }
                let reply = [
                    format!(
                        "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
                        body.len()
                    )
                    .into_bytes(),
                    body,
                ]
                .concat();
                let _ = stream.write_all(&reply).await;
                let _ = stream.shutdown().await;
            });
        }
    });
    let mut roots = RootCertStore::empty();
    roots.add(cert).expect("trust the test certificate");
    let client = ClientConfig::builder_with_provider(provider())
        .with_safe_default_protocol_versions()
        .expect("versions")
        .with_root_certificates(roots)
        .with_no_client_auth();
    (addr, Arc::new(client))
}

fn clients_trusting(config: Arc<ClientConfig>) -> TrackerClients {
    let http = HttpClient::with_tls_config(
        HttpConfig {
            timeout: Duration::from_secs(5),
            ..HttpConfig::default()
        },
        config,
    );
    TrackerClients::from_parts(http, UdpClient::default())
}

#[tokio::test]
async fn announce_over_tls() {
    let peers: Vec<SocketAddr> = vec!["10.1.1.1:6881".parse().expect("addr")];
    let (addr, config) = https_tracker(&["127.0.0.1"], announce_body(900, &peers)).await;
    let url = TrackerUrl::parse(&format!("https://{addr}/announce")).expect("url");
    let response = clients_trusting(config)
        .announce(&url, &request(AnnounceEvent::Started))
        .await
        .expect("announce");
    assert_eq!(response.peers, peers);
}

#[tokio::test]
async fn certificates_that_are_not_trusted_are_refused() {
    let (addr, _their_config) = https_tracker(&["127.0.0.1"], announce_body(900, &[])).await;
    let url = TrackerUrl::parse(&format!("https://{addr}/announce")).expect("url");
    // the default client trusts only the bundled public authorities
    let default_client = TrackerClients::new(
        HttpConfig {
            timeout: Duration::from_secs(5),
            ..HttpConfig::default()
        },
        Default::default(),
    )
    .expect("clients");
    let result = default_client
        .announce(&url, &request(AnnounceEvent::Started))
        .await;
    assert!(matches!(result, Err(TrackerError::Tls(_))), "{result:?}");
}

#[tokio::test]
async fn certificates_for_another_name_are_refused() {
    let (addr, config) = https_tracker(&["tracker.example"], announce_body(900, &[])).await;
    let url = TrackerUrl::parse(&format!("https://{addr}/announce")).expect("url");
    let result = clients_trusting(config)
        .announce(&url, &request(AnnounceEvent::Started))
        .await;
    assert!(matches!(result, Err(TrackerError::Tls(_))), "{result:?}");
}

#[tokio::test]
async fn plain_http_to_a_tls_port_fails_cleanly() {
    let (addr, config) = https_tracker(&["127.0.0.1"], announce_body(900, &[])).await;
    let url = TrackerUrl::parse(&format!("http://{addr}/announce")).expect("url");
    let result = clients_trusting(config)
        .announce(&url, &request(AnnounceEvent::Started))
        .await;
    assert!(result.is_err());
}

//! Controlled local trackers for the tests.
#![allow(dead_code, missing_docs, unreachable_pub)]

use std::net::SocketAddr;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use arivi_bencode::{Value, encode};
use arivi_protocol::tracker::{AnnounceEvent, AnnounceRequest};
use arivi_protocol::wire::PeerId;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::{TcpListener, UdpSocket};

/// What an HTTP mock does with a request.
pub enum Reply {
    /// 200 with a Content-Length.
    Body(Vec<u8>),
    /// Exactly these bytes, whatever they are.
    Raw(Vec<u8>),
    /// 200, chunked, one chunk per part.
    Chunked(Vec<Vec<u8>>),
    /// 200 without a length: the body ends when the connection closes.
    UntilClose(Vec<u8>),
    /// A redirect.
    Redirect(u16, String),
    /// An empty response with this status.
    Status(u16),
    /// Hang up without answering.
    Close,
    /// Accept the request and never answer.
    Stall,
    /// 200, sending the body a few bytes at a time.
    Dribble {
        body: Vec<u8>,
        step: usize,
        pause: Duration,
    },
}

pub struct MockHttp {
    pub addr: SocketAddr,
    /// Full request heads, in arrival order.
    pub requests: Arc<Mutex<Vec<String>>>,
}

impl MockHttp {
    pub async fn start(handler: impl Fn(&str, usize) -> Reply + Send + Sync + 'static) -> Self {
        let listener = TcpListener::bind("127.0.0.1:0").await.expect("bind");
        let addr = listener.local_addr().expect("addr");
        let requests: Arc<Mutex<Vec<String>>> = Arc::default();
        let handler = Arc::new(handler);
        let log = Arc::clone(&requests);
        tokio::spawn(async move {
            loop {
                let Ok((mut stream, _)) = listener.accept().await else {
                    return;
                };
                let (handler, log) = (Arc::clone(&handler), Arc::clone(&log));
                tokio::spawn(async move {
                    let mut head = Vec::new();
                    let mut chunk = [0u8; 1024];
                    while !head.windows(4).any(|w| w == b"\r\n\r\n") && head.len() < 16_384 {
                        match stream.read(&mut chunk).await {
                            Ok(0) | Err(_) => return,
                            Ok(n) => head.extend_from_slice(&chunk[..n]),
                        }
                    }
                    let text = String::from_utf8_lossy(&head).into_owned();
                    // Handlers match on the path; the query (info_hash and so on) is in the logged head.
                    let target = text
                        .split(' ')
                        .nth(1)
                        .unwrap_or("")
                        .split('?')
                        .next()
                        .unwrap_or("")
                        .to_owned();
                    let number = {
                        let mut log = log.lock().expect("lock");
                        log.push(text);
                        log.len() - 1
                    };
                    respond(&mut stream, handler(&target, number)).await;
                });
            }
        });
        Self { addr, requests }
    }

    pub fn url(&self, path: &str) -> String {
        format!("http://{}{path}", self.addr)
    }

    pub fn request_count(&self) -> usize {
        self.requests.lock().expect("lock").len()
    }

    pub fn first_request(&self) -> String {
        self.requests.lock().expect("lock")[0].clone()
    }
}

async fn respond(stream: &mut tokio::net::TcpStream, reply: Reply) {
    fn head(status: &str, extra: &str) -> Vec<u8> {
        format!("HTTP/1.1 {status}\r\n{extra}Connection: close\r\n\r\n").into_bytes()
    }
    let _ = match reply {
        Reply::Body(body) => {
            let mut out = head("200 OK", &format!("Content-Length: {}\r\n", body.len()));
            out.extend(body);
            stream.write_all(&out).await
        }
        Reply::Raw(bytes) => stream.write_all(&bytes).await,
        Reply::Chunked(parts) => {
            let mut out = head("200 OK", "Transfer-Encoding: chunked\r\n");
            for part in parts {
                out.extend(format!("{:x}\r\n", part.len()).into_bytes());
                out.extend(part);
                out.extend(b"\r\n");
            }
            out.extend(b"0\r\n\r\n");
            stream.write_all(&out).await
        }
        Reply::UntilClose(body) => {
            let mut out = head("200 OK", "");
            out.extend(body);
            stream.write_all(&out).await
        }
        Reply::Redirect(status, location) => {
            stream
                .write_all(&head(
                    &format!("{status} Moved"),
                    &format!("Location: {location}\r\nContent-Length: 0\r\n"),
                ))
                .await
        }
        Reply::Status(status) => {
            stream
                .write_all(&head(&format!("{status} Error"), "Content-Length: 0\r\n"))
                .await
        }
        Reply::Close => return,
        Reply::Stall => {
            tokio::time::sleep(Duration::from_secs(3600)).await;
            return;
        }
        Reply::Dribble { body, step, pause } => {
            let mut out = head("200 OK", &format!("Content-Length: {}\r\n", body.len()));
            out.extend(&body);
            for part in out.chunks(step) {
                if stream.write_all(part).await.is_err() {
                    return;
                }
                tokio::time::sleep(pause).await;
            }
            Ok(())
        }
    };
    let _ = stream.shutdown().await;
}

/// A bencoded announce response.
pub fn announce_body(interval: i64, peers: &[SocketAddr]) -> Vec<u8> {
    let mut compact = Vec::new();
    let mut compact6 = Vec::new();
    for peer in peers {
        match peer {
            SocketAddr::V4(a) => {
                compact.extend(a.ip().octets());
                compact.extend(a.port().to_be_bytes());
            }
            SocketAddr::V6(a) => {
                compact6.extend(a.ip().octets());
                compact6.extend(a.port().to_be_bytes());
            }
        }
    }
    let mut dict = std::collections::BTreeMap::new();
    dict.insert(b"interval".to_vec(), Value::Int(interval));
    dict.insert(b"complete".to_vec(), Value::Int(5));
    dict.insert(b"incomplete".to_vec(), Value::Int(2));
    dict.insert(b"peers".to_vec(), Value::Bytes(compact));
    if !compact6.is_empty() {
        dict.insert(b"peers6".to_vec(), Value::Bytes(compact6));
    }
    encode(&Value::Dict(dict))
}

pub fn failure_body(reason: &str) -> Vec<u8> {
    let dict = std::collections::BTreeMap::from([(
        b"failure reason".to_vec(),
        Value::Bytes(reason.as_bytes().to_vec()),
    )]);
    encode(&Value::Dict(dict))
}

pub fn request(event: AnnounceEvent) -> AnnounceRequest {
    AnnounceRequest {
        info_hash:
            *b"\x12\x34\x56\x78\x9a\xbc\xde\xf0\x11\x22\x33\x44\x55\x66\x77\x88\x99\xaa\xbb\xcc",
        peer_id: PeerId::from_bytes(*b"-AR0100-abcdefghijkl"),
        port: 6881,
        uploaded: 10,
        downloaded: 20,
        left: 30,
        event,
        num_want: Some(50),
        key: 0xcafe_f00d,
        tracker_id: None,
    }
}

// ---- UDP -----------------------------------------------------------------------------

/// How a UDP mock answers.
/// Datagrams received, with their senders.
pub type DatagramLog = Arc<Mutex<Vec<(Vec<u8>, SocketAddr)>>>;

pub struct UdpMock {
    pub addr: SocketAddr,
    /// Every datagram received, with its sender.
    pub received: DatagramLog,
}

/// A decision for one datagram: the datagrams to send back (possibly none) and where from.
pub type UdpHandler = dyn Fn(&[u8], SocketAddr, usize) -> Vec<Vec<u8>> + Send + Sync;

impl UdpMock {
    pub async fn start(bind: &str, handler: Box<UdpHandler>) -> Option<Self> {
        let socket = UdpSocket::bind(bind).await.ok()?;
        let addr = socket.local_addr().ok()?;
        let received: DatagramLog = Arc::default();
        let log = Arc::clone(&received);
        tokio::spawn(async move {
            let mut buf = vec![0u8; 4096];
            loop {
                let Ok((n, from)) = socket.recv_from(&mut buf).await else {
                    return;
                };
                let number = {
                    let mut log = log.lock().expect("lock");
                    log.push((buf[..n].to_vec(), from));
                    log.len() - 1
                };
                for reply in handler(&buf[..n], from, number) {
                    let _ = socket.send_to(&reply, from).await;
                }
            }
        });
        Some(Self { addr, received })
    }

    pub fn url(&self) -> String {
        format!("udp://{}/announce", self.addr)
    }

    pub fn datagrams(&self) -> Vec<Vec<u8>> {
        self.received
            .lock()
            .expect("lock")
            .iter()
            .map(|(d, _)| d.clone())
            .collect()
    }
}

pub const CONNECTION_ID: i64 = 0x1122_3344_5566_7788;

/// A BEP 15 tracker that answers correctly.
pub fn well_behaved(peers: Vec<SocketAddr>) -> Box<UdpHandler> {
    Box::new(move |datagram, _, _| respond_udp(datagram, &peers).into_iter().collect())
}

pub fn respond_udp(datagram: &[u8], peers: &[SocketAddr]) -> Option<Vec<u8>> {
    let action = u32::from_be_bytes(datagram.get(8..12)?.try_into().ok()?);
    let tid = datagram.get(12..16)?;
    let mut out = Vec::new();
    match action {
        0 => {
            out.extend(0u32.to_be_bytes());
            out.extend(tid);
            out.extend(CONNECTION_ID.to_be_bytes());
        }
        1 => {
            // a tracker validates the connection id; ours accepts only the one it issued
            if datagram[..8] != CONNECTION_ID.to_be_bytes() {
                out.extend(3u32.to_be_bytes());
                out.extend(tid);
                out.extend(b"bad connection id");
                return Some(out);
            }
            out.extend(1u32.to_be_bytes());
            out.extend(tid);
            out.extend(900u32.to_be_bytes());
            out.extend(2u32.to_be_bytes());
            out.extend(5u32.to_be_bytes());
            for peer in peers {
                match peer {
                    SocketAddr::V4(a) => {
                        out.extend(a.ip().octets());
                        out.extend(a.port().to_be_bytes());
                    }
                    SocketAddr::V6(a) => {
                        out.extend(a.ip().octets());
                        out.extend(a.port().to_be_bytes());
                    }
                }
            }
        }
        2 => {
            out.extend(2u32.to_be_bytes());
            out.extend(tid);
            for (i, _) in datagram[16..].chunks(20).enumerate() {
                for n in [5u32, 9 + i as u32, 2] {
                    out.extend(n.to_be_bytes());
                }
            }
        }
        _ => return None,
    }
    Some(out)
}

pub fn udp_error(tid: &[u8], message: &str) -> Vec<u8> {
    [3u32.to_be_bytes().as_slice(), tid, message.as_bytes()].concat()
}

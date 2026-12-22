//! The UDP tracker client.
//!
//! Every request uses a fresh socket on a random port, so tracker traffic is not tied to one
//! port and replies from anywhere else are ignored. Lost packets are resent with doubling
//! waits (BEP 15 suggests 15 s doubling; that is too slow for a client that wants peers now).

use std::net::SocketAddr;
use std::time::Duration;

use tokio::net::UdpSocket;
use tokio::time::{Instant, timeout, timeout_at};

use super::super::error::TrackerError;
use super::super::types::{AnnounceRequest, AnnounceResponse, ScrapeEntry};
use super::super::url::TrackerUrl;
use super::packet::{self, Response};

/// Timing of UDP requests.
#[derive(Debug, Clone, Copy)]
pub struct UdpConfig {
    /// How long to wait for the first reply; doubled after each resend.
    pub initial_timeout: Duration,
    /// Packets sent per step (connect, then announce) before giving up.
    pub max_attempts: u32,
    /// Time for the whole request.
    pub timeout: Duration,
}

impl Default for UdpConfig {
    fn default() -> Self {
        Self {
            initial_timeout: Duration::from_secs(2),
            max_attempts: 4,
            timeout: Duration::from_secs(15),
        }
    }
}

/// Talks to UDP trackers.
#[derive(Debug, Clone, Default)]
pub struct UdpClient {
    config: UdpConfig,
}

impl UdpClient {
    /// A client with the given timing.
    pub fn new(config: UdpConfig) -> Self {
        Self { config }
    }

    /// Announces to a tracker.
    pub async fn announce(
        &self,
        url: &TrackerUrl,
        request: &AnnounceRequest,
    ) -> Result<AnnounceResponse, TrackerError> {
        let response = self
            .request(url, packet::ACTION_ANNOUNCE, |connection, tid| {
                packet::announce_request(connection, tid, request).to_vec()
            })
            .await?;
        match response {
            Response::Announce(r) => Ok(r),
            _ => Err(TrackerError::InvalidResponse(
                "unexpected reply to announce",
            )),
        }
    }

    /// Scrapes up to 74 torrents.
    pub async fn scrape(
        &self,
        url: &TrackerUrl,
        info_hashes: &[[u8; 20]],
    ) -> Result<Vec<ScrapeEntry>, TrackerError> {
        let hashes = &info_hashes[..info_hashes.len().min(packet::MAX_SCRAPE_HASHES)];
        let response = self
            .request(url, packet::ACTION_SCRAPE, |connection, tid| {
                packet::scrape_request(connection, tid, hashes)
            })
            .await?;
        match response {
            Response::Scrape(counts) => Ok(packet::scrape_entries(hashes, &counts)),
            _ => Err(TrackerError::InvalidResponse("unexpected reply to scrape")),
        }
    }

    async fn request(
        &self,
        url: &TrackerUrl,
        action: u32,
        build: impl Fn(i64, u32) -> Vec<u8>,
    ) -> Result<Response, TrackerError> {
        timeout(self.config.timeout, async {
            let addresses: Vec<SocketAddr> = tokio::net::lookup_host((url.host(), url.port()))
                .await
                .map_err(|_| TrackerError::Resolve(url.host().to_owned()))?
                .collect();
            let mut last = TrackerError::Resolve(url.host().to_owned());
            for address in addresses {
                match self.exchange(address, action, &build).await {
                    Ok(response) => return Ok(response),
                    // A tracker that answers with an error is reachable; asking its other addresses will not help.
                    Err(e @ TrackerError::Failure(_)) => return Err(e),
                    Err(e) => last = e,
                }
            }
            Err(last)
        })
        .await
        .map_err(|_| TrackerError::Timeout)?
    }

    async fn exchange(
        &self,
        tracker: SocketAddr,
        action: u32,
        build: &impl Fn(i64, u32) -> Vec<u8>,
    ) -> Result<Response, TrackerError> {
        let socket = UdpSocket::bind(if tracker.is_ipv4() {
            "0.0.0.0:0"
        } else {
            "[::]:0"
        })
        .await?;
        let connection = match self
            .round_trip(&socket, tracker, packet::ACTION_CONNECT, |tid| {
                packet::connect_request(tid).to_vec()
            })
            .await?
        {
            Response::Connect(id) => id,
            _ => return Err(TrackerError::InvalidResponse("unexpected reply to connect")),
        };
        self.round_trip(&socket, tracker, action, |tid| build(connection, tid))
            .await
    }

    /// Sends one request, resending with doubling waits, and returns the matching reply.
    async fn round_trip(
        &self,
        socket: &UdpSocket,
        tracker: SocketAddr,
        expected_action: u32,
        make: impl Fn(u32) -> Vec<u8>,
    ) -> Result<Response, TrackerError> {
        // The same transaction id for every resend, so a late reply to an earlier try still counts.
        let transaction_id = super::super::random_u32()?;
        let datagram = make(transaction_id);
        let mut wait = self.config.initial_timeout;
        let mut buf = vec![0u8; 8192];
        for _ in 0..self.config.max_attempts.max(1) {
            socket.send_to(&datagram, tracker).await?;
            let deadline = Instant::now() + wait;
            loop {
                let Ok(received) = timeout_at(deadline, socket.recv_from(&mut buf)).await else {
                    break;
                };
                let (len, from) = received?;
                // Anything from another address, or not for this transaction, is noise or an attack.
                if from != tracker {
                    continue;
                }
                match packet::parse_response(&buf[..len], transaction_id, tracker.is_ipv6())? {
                    None => continue,
                    Some(Response::Error(message)) => return Err(TrackerError::Failure(message)),
                    Some(response) if action_of(&response) == expected_action => {
                        return Ok(response);
                    }
                    Some(_) => return Err(TrackerError::InvalidResponse("unexpected action")),
                }
            }
            wait *= 2;
        }
        Err(TrackerError::Timeout)
    }
}

fn action_of(response: &Response) -> u32 {
    match response {
        Response::Connect(_) => packet::ACTION_CONNECT,
        Response::Announce(_) => packet::ACTION_ANNOUNCE,
        Response::Scrape(_) => packet::ACTION_SCRAPE,
        Response::Error(_) => packet::ACTION_ERROR,
    }
}

//! The seam between tracker policy and the network.

use std::future::Future;

use super::error::TrackerError;
use super::http::{self, HttpClient, HttpConfig};
use super::types::{AnnounceRequest, AnnounceResponse, ScrapeEntry};
use super::udp::{UdpClient, UdpConfig};
use super::url::{Scheme, TrackerUrl};

/// Something that can announce to and scrape trackers. The real implementation is
/// [`TrackerClients`]; tests substitute a scripted one so that the announcer can be
/// run on a virtual clock.
pub trait TrackerTransport: Send + Sync + 'static {
    /// Announces to one tracker.
    fn announce(
        &self,
        url: &TrackerUrl,
        request: &AnnounceRequest,
    ) -> impl Future<Output = Result<AnnounceResponse, TrackerError>> + Send;

    /// Asks one tracker for the counts of some torrents.
    fn scrape(
        &self,
        url: &TrackerUrl,
        info_hashes: &[[u8; 20]],
    ) -> impl Future<Output = Result<Vec<ScrapeEntry>, TrackerError>> + Send;
}

/// The HTTP, HTTPS and UDP clients together.
#[derive(Debug, Clone)]
pub struct TrackerClients {
    http: HttpClient,
    udp: UdpClient,
}

impl TrackerClients {
    /// Builds both clients.
    pub fn new(http: HttpConfig, udp: UdpConfig) -> Result<Self, TrackerError> {
        Ok(Self {
            http: HttpClient::new(http)?,
            udp: UdpClient::new(udp),
        })
    }

    /// Combines clients that were configured separately.
    pub fn from_parts(http: HttpClient, udp: UdpClient) -> Self {
        Self { http, udp }
    }

    /// Both clients with default limits.
    pub fn with_defaults() -> Result<Self, TrackerError> {
        Self::new(HttpConfig::default(), UdpConfig::default())
    }
}

impl TrackerTransport for TrackerClients {
    async fn announce(
        &self,
        url: &TrackerUrl,
        request: &AnnounceRequest,
    ) -> Result<AnnounceResponse, TrackerError> {
        match url.scheme() {
            Scheme::Udp => self.udp.announce(url, request).await,
            Scheme::Http | Scheme::Https => {
                let target = http::announce_target(url, request)?;
                http::parse_announce(&self.http.get(url, &target).await?)
            }
        }
    }

    async fn scrape(
        &self,
        url: &TrackerUrl,
        info_hashes: &[[u8; 20]],
    ) -> Result<Vec<ScrapeEntry>, TrackerError> {
        match url.scheme() {
            Scheme::Udp => self.udp.scrape(url, info_hashes).await,
            Scheme::Http | Scheme::Https => {
                let scrape_url = url
                    .scrape_url()
                    .ok_or(TrackerError::Unsupported("this tracker has no scrape URL"))?;
                let target = http::scrape_target(&scrape_url, info_hashes)?;
                http::parse_scrape(&self.http.get(&scrape_url, &target).await?, info_hashes)
            }
        }
    }
}

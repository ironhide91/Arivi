//! What is sent to and received from trackers, whatever the transport.

use std::net::{IpAddr, SocketAddr};
use std::time::Duration;

use crate::wire::PeerId;

/// The `event` of an announce.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum AnnounceEvent {
    /// A regular update.
    #[default]
    None,
    /// First announce of a session.
    Started,
    /// The download finished.
    Completed,
    /// The client is shutting down or stopping this torrent.
    Stopped,
}

/// Everything an announce tells a tracker.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AnnounceRequest {
    /// The 20-byte info hash (truncated SHA-256 for v2 torrents).
    pub info_hash: [u8; 20],
    /// Our peer id.
    pub peer_id: PeerId,
    /// The port we accept connections on.
    pub port: u16,
    /// Bytes uploaded in this session.
    pub uploaded: u64,
    /// Bytes downloaded in this session.
    pub downloaded: u64,
    /// Bytes still missing.
    pub left: u64,
    /// The reason for this announce.
    pub event: AnnounceEvent,
    /// How many peers we would like; `None` leaves it to the tracker.
    pub num_want: Option<u32>,
    /// A random number identifying us across IP changes. Constant for a torrent session.
    pub key: u32,
    /// The `tracker id` an earlier response gave us, to send back.
    pub tracker_id: Option<String>,
}

/// A tracker's answer to an announce.
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct AnnounceResponse {
    /// How long to wait before the next regular announce.
    pub interval: Duration,
    /// The shortest wait the tracker accepts.
    pub min_interval: Option<Duration>,
    /// Send this back as `trackerid` next time.
    pub tracker_id: Option<String>,
    /// Peers that have the whole torrent, if the tracker says.
    pub seeders: Option<u32>,
    /// Peers still downloading, if the tracker says.
    pub leechers: Option<u32>,
    /// Times the torrent was downloaded completely, if the tracker says.
    pub downloaded: Option<u32>,
    /// Peers to connect to, without duplicates.
    pub peers: Vec<SocketAddr>,
    /// A message from the tracker that is not an error.
    pub warning: Option<String>,
    /// Our address as the tracker sees it.
    pub external_ip: Option<IpAddr>,
}

/// The counts a tracker keeps for one torrent.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ScrapeEntry {
    /// The torrent.
    pub info_hash: [u8; 20],
    /// Peers with the whole torrent.
    pub seeders: u32,
    /// Peers still downloading.
    pub leechers: u32,
    /// Completed downloads.
    pub completed: u32,
}

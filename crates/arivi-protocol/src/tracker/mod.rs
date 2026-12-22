//! Trackers: HTTP(S) (BEP 3, 23, 7, 48), UDP (BEP 15) and tiers (BEP 12).

mod announcer;
mod error;
pub mod http;
mod list;
mod transport;
mod types;
pub mod udp;
mod url;

pub use announcer::{
    AnnouncerConfig, AnnouncerHandle, TrackerEvent, TransferStats, spawn_announcer,
};
pub use error::TrackerError;
pub use http::{HttpClient, HttpConfig};
pub use list::{ListConfig, Selection, TrackerId, TrackerList, TrackerState};
pub use transport::{TrackerClients, TrackerTransport};
pub use types::{AnnounceEvent, AnnounceRequest, AnnounceResponse, ScrapeEntry};
pub use udp::{UdpClient, UdpConfig};
pub use url::{Scheme, TrackerUrl};

/// A random number from the operating system, for transaction ids and announce keys.
pub fn random_u32() -> Result<u32, TrackerError> {
    let mut bytes = [0u8; 4];
    getrandom::fill(&mut bytes)
        .map_err(|e| TrackerError::Io(std::io::Error::other(e.to_string())))?;
    Ok(u32::from_be_bytes(bytes))
}

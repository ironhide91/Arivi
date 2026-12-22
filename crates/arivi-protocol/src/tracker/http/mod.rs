//! HTTP and HTTPS trackers (BEP 3, BEP 23, BEP 7, BEP 48).

mod client;
mod query;
pub(crate) mod response;
pub mod wire;

pub use client::{HttpClient, HttpConfig};
pub use query::{announce_target, escape, scrape_target};
pub use response::{parse_announce, parse_scrape};

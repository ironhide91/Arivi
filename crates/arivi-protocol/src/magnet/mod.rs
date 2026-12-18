//! Magnet links (BEP 9, BEP 53, BEP 52).
//!
//! Like libtorrent, parsing is lenient: unknown or malformed optional parameters are
//! ignored. Only the info hash is required, and a bad one is an error.

mod percent;

use std::fmt;
use std::net::SocketAddr;
use std::ops::RangeInclusive;
use std::str::FromStr;

use arivi_core::{InfoHash, InfoHashError, InfoHashV1, InfoHashV2};

/// Longest URI accepted, to bound the work done on untrusted input.
pub const MAX_URI_LENGTH: usize = 64 * 1024;

/// Why a magnet link was rejected.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
#[non_exhaustive]
pub enum MagnetError {
    /// Does not start with `magnet:?`.
    #[error("not a magnet URI")]
    NotMagnet,
    /// Longer than [`MAX_URI_LENGTH`].
    #[error("magnet URI too long")]
    TooLong,
    /// An `xt` parameter that is not a valid hash.
    #[error("invalid info hash")]
    InvalidInfoHash,
    /// No `xt=urn:btih:` or `xt=urn:btmh:` parameter.
    #[error("magnet URI has no info hash")]
    MissingInfoHash,
}

impl From<InfoHashError> for MagnetError {
    fn from(_: InfoHashError) -> Self {
        Self::InvalidInfoHash
    }
}

/// A parsed magnet link.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct MagnetLink {
    /// The torrent's identity.
    pub info_hash: InfoHash,
    /// `dn`: a name to show before the metadata arrives.
    pub display_name: Option<String>,
    /// `tr`: tracker URLs (http, https or udp), in order.
    pub trackers: Vec<String>,
    /// `ws`: web seed URLs, percent-decoded.
    pub web_seeds: Vec<String>,
    /// `x.pe`: peers to connect to right away.
    pub peers: Vec<SocketAddr>,
    /// `so`: file index ranges to download (BEP 53). `None` means all files.
    /// `Some` but empty means the parameter was present and selected nothing.
    pub selected_files: Option<Vec<RangeInclusive<u32>>>,
}

impl MagnetLink {
    /// A link with only an info hash.
    pub fn new(info_hash: InfoHash) -> Self {
        Self {
            info_hash,
            display_name: None,
            trackers: Vec::new(),
            web_seeds: Vec::new(),
            peers: Vec::new(),
            selected_files: None,
        }
    }

    /// Parses a magnet URI.
    pub fn parse(uri: &str) -> Result<Self, MagnetError> {
        if uri.len() > MAX_URI_LENGTH {
            return Err(MagnetError::TooLong);
        }
        let query = strip_prefix_ignore_case(uri, "magnet:?").ok_or(MagnetError::NotMagnet)?;

        let (mut v1, mut v2) = (None, None);
        let mut link = Self::new(InfoHash::V1(InfoHashV1::from_bytes([0; 20])));
        for param in query.split('&') {
            let (name, value) = param.split_once('=').unwrap_or((param, ""));
            match parameter_name(name).as_str() {
                "xt" => {
                    let decoded;
                    let value = if value.contains('%') {
                        decoded = percent::decode(value).ok_or(MagnetError::InvalidInfoHash)?;
                        decoded.as_str()
                    } else {
                        value
                    };
                    if let Some(hash) = strip_prefix_ignore_case(value, "urn:btih:") {
                        v1 = Some(match hash.len() {
                            40 => InfoHashV1::from_hex(hash)?,
                            32 => InfoHashV1::from_base32(hash)?,
                            _ => return Err(MagnetError::InvalidInfoHash),
                        });
                    } else if let Some(hash) = strip_prefix_ignore_case(value, "urn:btmh:") {
                        // 0x12 0x20: the multihash code for a 32-byte SHA-256.
                        let hash = strip_prefix_ignore_case(hash, "1220")
                            .ok_or(MagnetError::InvalidInfoHash)?;
                        v2 = Some(InfoHashV2::from_hex(hash)?);
                    }
                }
                "dn" => link.display_name = percent::decode(value),
                "tr" => {
                    if let Some(url) = percent::decode(value).filter(|u| is_tracker_url(u)) {
                        link.trackers.push(url);
                    }
                }
                "ws" => link
                    .web_seeds
                    .extend(percent::decode(value).filter(|u| !u.is_empty())),
                "x.pe" => {
                    let peer = percent::decode(value).and_then(|p| p.parse::<SocketAddr>().ok());
                    link.peers.extend(peer);
                }
                "so" => {
                    if let Some(ranges) = parse_selection(value) {
                        link.selected_files = Some(ranges);
                    }
                }
                _ => {}
            }
        }
        link.info_hash = match (v1, v2) {
            (Some(v1), Some(v2)) => InfoHash::Hybrid { v1, v2 },
            (Some(v1), None) => InfoHash::V1(v1),
            (None, Some(v2)) => InfoHash::V2(v2),
            (None, None) => return Err(MagnetError::MissingInfoHash),
        };
        Ok(link)
    }
}

impl FromStr for MagnetLink {
    type Err = MagnetError;

    fn from_str(uri: &str) -> Result<Self, Self::Err> {
        Self::parse(uri)
    }
}

impl fmt::Display for MagnetLink {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let mut out = String::from("magnet:?");
        let mut first = true;
        let mut param = |out: &mut String, name: &str, value: &str, encode: bool| {
            if !std::mem::take(&mut first) {
                out.push('&');
            }
            out.push_str(name);
            out.push('=');
            if encode {
                percent::encode(value, out);
            } else {
                out.push_str(value);
            }
        };
        if let Some(v1) = self.info_hash.v1() {
            param(&mut out, "xt", &format!("urn:btih:{v1}"), false);
        }
        if let Some(v2) = self.info_hash.v2() {
            param(&mut out, "xt", &format!("urn:btmh:1220{v2}"), false);
        }
        if let Some(name) = &self.display_name {
            param(&mut out, "dn", name, true);
        }
        for tracker in &self.trackers {
            param(&mut out, "tr", tracker, true);
        }
        for seed in &self.web_seeds {
            param(&mut out, "ws", seed, true);
        }
        for peer in &self.peers {
            param(&mut out, "x.pe", &peer.to_string(), true);
        }
        if let Some(ranges) = &self.selected_files {
            let parts: Vec<String> = ranges
                .iter()
                .map(|r| {
                    if r.start() == r.end() {
                        r.start().to_string()
                    } else {
                        format!("{}-{}", r.start(), r.end())
                    }
                })
                .collect();
            param(&mut out, "so", &parts.join(","), false);
        }
        f.write_str(&out)
    }
}

fn strip_prefix_ignore_case<'a>(text: &'a str, prefix: &str) -> Option<&'a str> {
    let head = text.get(..prefix.len())?;
    head.eq_ignore_ascii_case(prefix)
        .then(|| &text[prefix.len()..])
}

/// Lower-cased name without a numeric suffix: `tr.1` is `tr`, `x.pe` stays.
fn parameter_name(name: &str) -> String {
    let lower = name.to_ascii_lowercase();
    match lower.split_once('.') {
        Some((base, suffix)) if suffix.bytes().all(|b| b.is_ascii_digit()) => base.to_owned(),
        _ => lower,
    }
}

fn is_tracker_url(url: &str) -> bool {
    ["http://", "https://", "udp://"]
        .iter()
        .any(|scheme| strip_prefix_ignore_case(url, scheme).is_some_and(|rest| !rest.is_empty()))
}

/// `so=0,2,4-6`. The whole parameter is ignored if it has other characters.
fn parse_selection(value: &str) -> Option<Vec<RangeInclusive<u32>>> {
    if !value
        .bytes()
        .all(|b| b.is_ascii_digit() || b == b'-' || b == b',')
    {
        return None;
    }
    let ranges = value
        .split(',')
        .filter_map(|token| {
            let (start, end) = token.split_once('-').unwrap_or((token, token));
            let (start, end) = (start.parse::<u32>().ok()?, end.parse::<u32>().ok()?);
            (start <= end).then_some(start..=end)
        })
        .collect();
    Some(ranges)
}

#[cfg(test)]
mod tests {
    use super::*;

    const HEX: &str = "0123456789abcdef0123456789abcdef01234567";

    fn hash() -> InfoHash {
        InfoHash::V1(InfoHashV1::from_hex(HEX).expect("valid"))
    }

    #[test]
    fn minimal_and_case_insensitive() {
        let expected = MagnetLink::new(hash());
        assert_eq!(
            MagnetLink::parse(&format!("magnet:?xt=urn:btih:{HEX}")),
            Ok(expected.clone())
        );
        assert_eq!(
            MagnetLink::parse(&format!("MAGNET:?XT=URN:BTIH:{}", HEX.to_uppercase())),
            Ok(expected)
        );
    }

    #[test]
    fn base32_form() {
        let link = MagnetLink::parse("magnet:?xt=urn:btih:MFRGGZDFMZTWQ2LKNNWG23TPOBYXE43U")
            .expect("valid");
        assert_eq!(&link.info_hash.v1().expect("v1").as_bytes()[..5], b"abcde");
    }

    #[test]
    fn all_parameters() {
        let uri = format!(
            "magnet:?xt=urn:btih:{HEX}&dn=My+Movie%20%281%29&tr=udp%3A%2F%2Ft.example%3A80%2Fa&tr.1=http://h/a\
             &tr.2=ftp://nope&ws=http%3A%2F%2Fw%2Fx&x.pe=1.2.3.4:6881&x.pe=%5B%3A%3A1%5D%3A7&x.pe=junk&so=0,2,4-6,9-3,x&unknown=1"
        );
        let link = MagnetLink::parse(&uri).expect("valid");
        assert_eq!(link.display_name.as_deref(), Some("My Movie (1)"));
        assert_eq!(link.trackers, ["udp://t.example:80/a", "http://h/a"]);
        assert_eq!(link.web_seeds, ["http://w/x"]);
        assert_eq!(link.peers.len(), 2);
        // `so` with a stray character is ignored entirely
        assert_eq!(link.selected_files, None);
        let link = MagnetLink::parse(&format!("magnet:?xt=urn:btih:{HEX}&so=0,2,4-6,9-3,,"))
            .expect("valid");
        assert_eq!(link.selected_files, Some(vec![0..=0, 2..=2, 4..=6]));
    }

    #[test]
    fn hybrid_and_v2() {
        let v2 = "ab".repeat(32);
        let both = MagnetLink::parse(&format!("magnet:?xt=urn:btih:{HEX}&xt=urn:btmh:1220{v2}"))
            .expect("valid");
        assert!(matches!(both.info_hash, InfoHash::Hybrid { .. }));
        let only = MagnetLink::parse(&format!("magnet:?xt=urn:btmh:1220{v2}")).expect("valid");
        assert!(matches!(only.info_hash, InfoHash::V2(_)));
        assert_eq!(only.to_string(), format!("magnet:?xt=urn:btmh:1220{v2}"));
    }

    #[test]
    fn errors() {
        let bad = |uri: &str| MagnetLink::parse(uri).expect_err(uri);
        assert_eq!(bad("http://example.com"), MagnetError::NotMagnet);
        assert_eq!(bad("magnet:"), MagnetError::NotMagnet);
        assert_eq!(bad("magnet:?"), MagnetError::MissingInfoHash);
        assert_eq!(bad("magnet:?dn=x"), MagnetError::MissingInfoHash);
        assert_eq!(bad("magnet:?xt=urn:sha1:abc"), MagnetError::MissingInfoHash);
        assert_eq!(bad("magnet:?xt=urn:btih:abc"), MagnetError::InvalidInfoHash);
        assert_eq!(
            bad(&format!("magnet:?xt=urn:btih:{}", "g".repeat(40))),
            MagnetError::InvalidInfoHash
        );
        assert_eq!(
            bad("magnet:?xt=urn:btmh:1221aa"),
            MagnetError::InvalidInfoHash
        );
        assert_eq!(
            bad(&format!(
                "magnet:?xt=urn:btih:{}",
                "a".repeat(MAX_URI_LENGTH)
            )),
            MagnetError::TooLong
        );
        assert_eq!(bad("magnet:?xt=%zz"), MagnetError::InvalidInfoHash);
    }

    #[test]
    fn percent_encoded_xt() {
        let link = MagnetLink::parse(&format!("magnet:?xt=urn%3Abtih%3A{HEX}")).expect("valid");
        assert_eq!(link.info_hash, hash());
    }
}

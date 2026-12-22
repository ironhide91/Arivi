//! Building announce and scrape requests for HTTP trackers.

use std::fmt::Write;

use super::super::error::TrackerError;
use super::super::types::{AnnounceEvent, AnnounceRequest};
use super::super::url::TrackerUrl;

/// Percent-encodes arbitrary bytes: only `A-Z a-z 0-9 - . _ ~` stay as they are.
pub fn escape(bytes: &[u8]) -> String {
    let mut out = String::with_capacity(bytes.len() * 3);
    for &byte in bytes {
        if byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'.' | b'_' | b'~') {
            out.push(char::from(byte));
        } else {
            // Writing to a String cannot fail.
            let _ = write!(out, "%{byte:02X}");
        }
    }
    out
}

fn join(url: &TrackerUrl) -> Result<String, TrackerError> {
    if url.has_reserved_query() {
        return Err(TrackerError::InvalidUrl(
            "query contains announce parameters",
        ));
    }
    let base = url.path_and_query();
    let separator = if base.contains('?') { '&' } else { '?' };
    Ok(format!("{base}{separator}"))
}

/// The request target (path and query) of an announce.
pub fn announce_target(
    url: &TrackerUrl,
    request: &AnnounceRequest,
) -> Result<String, TrackerError> {
    let mut target = join(url)?;
    let _ = write!(
        target,
        "info_hash={}&peer_id={}&port={}&uploaded={}&downloaded={}&left={}&key={:08X}",
        escape(&request.info_hash),
        escape(request.peer_id.as_bytes()),
        request.port,
        request.uploaded,
        request.downloaded,
        request.left,
        request.key,
    );
    match request.event {
        AnnounceEvent::None => {}
        AnnounceEvent::Started => target.push_str("&event=started"),
        AnnounceEvent::Completed => target.push_str("&event=completed"),
        AnnounceEvent::Stopped => target.push_str("&event=stopped"),
    }
    if let Some(n) = request.num_want {
        let _ = write!(target, "&numwant={n}");
    }
    target.push_str("&compact=1&no_peer_id=1");
    if let Some(id) = &request.tracker_id {
        let _ = write!(target, "&trackerid={}", escape(id.as_bytes()));
    }
    Ok(target)
}

/// The request target of a scrape for one or more torrents.
pub fn scrape_target(url: &TrackerUrl, info_hashes: &[[u8; 20]]) -> Result<String, TrackerError> {
    let mut target = join(url)?;
    let parts: Vec<String> = info_hashes
        .iter()
        .map(|h| format!("info_hash={}", escape(h)))
        .collect();
    target.push_str(&parts.join("&"));
    Ok(target)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::wire::PeerId;

    fn request() -> AnnounceRequest {
        AnnounceRequest {
            info_hash: *b"\x00\x01\x20\x7f\x80\xff abc~._-ABCxyz",
            peer_id: PeerId::from_bytes(*b"-AR0100-abcdefghijkl"),
            port: 6881,
            uploaded: 1,
            downloaded: 2,
            left: 3,
            event: AnnounceEvent::Started,
            num_want: Some(50),
            key: 0xdead_beef,
            tracker_id: None,
        }
    }

    #[test]
    fn escaping() {
        assert_eq!(escape(b"azAZ09-._~"), "azAZ09-._~");
        assert_eq!(escape(&[0, b' ', b'/', b'%', 0xff]), "%00%20%2F%25%FF");
        assert_eq!(escape(b""), "");
    }

    #[test]
    fn announce_query_is_exact() {
        let url = TrackerUrl::parse("http://t.example/announce").expect("url");
        assert_eq!(
            announce_target(&url, &request()).expect("query"),
            "/announce?info_hash=%00%01%20%7F%80%FF%20abc~._-ABCxyz&peer_id=-AR0100-abcdefghijkl&port=6881\
             &uploaded=1&downloaded=2&left=3&key=DEADBEEF&event=started&numwant=50&compact=1&no_peer_id=1"
        );
    }

    #[test]
    fn existing_query_is_extended_and_unsafe_ones_refused() {
        let mut r = request();
        r.event = AnnounceEvent::None;
        r.num_want = None;
        r.tracker_id = Some("id 1".into());
        let url = TrackerUrl::parse("http://t/announce?passkey=abc").expect("url");
        let target = announce_target(&url, &r).expect("query");
        assert!(target.starts_with("/announce?passkey=abc&info_hash="));
        assert!(target.ends_with("&compact=1&no_peer_id=1&trackerid=id%201"));
        assert!(!target.contains("event=") && !target.contains("numwant"));
        let evil = TrackerUrl::parse("http://t/announce?left=0").expect("url");
        assert!(announce_target(&evil, &r).is_err());
    }

    #[test]
    fn scrape_query() {
        let url = TrackerUrl::parse("http://t/scrape").expect("url");
        assert_eq!(
            scrape_target(&url, &[[1; 20], [0xff; 20]]).expect("query"),
            format!(
                "/scrape?info_hash={}&info_hash={}",
                "%01".repeat(20),
                "%FF".repeat(20)
            )
        );
    }
}

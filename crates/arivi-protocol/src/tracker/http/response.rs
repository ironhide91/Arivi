//! Reading the bencoded body of an HTTP tracker response.

use std::collections::HashSet;
use std::net::{IpAddr, Ipv4Addr, Ipv6Addr, SocketAddr};
use std::time::Duration;

use arivi_bencode::{Limits, Ref};

use super::super::error::TrackerError;
use super::super::types::{AnnounceResponse, ScrapeEntry};

/// libtorrent clamps intervals to a week.
const MAX_INTERVAL: i64 = 7 * 24 * 60 * 60;
const DEFAULT_INTERVAL: i64 = 1800;

fn invalid(what: &'static str) -> TrackerError {
    TrackerError::InvalidResponse(what)
}

fn seconds(value: Option<i64>, default: Option<i64>) -> Option<Duration> {
    value
        .or(default)
        .map(|n| Duration::from_secs(n.clamp(0, MAX_INTERVAL) as u64))
}

fn count(dict: Ref<'_, '_>, key: &[u8]) -> Option<u32> {
    dict.get(key)
        .and_then(Ref::as_int)
        .and_then(|n| u32::try_from(n).ok())
}

fn text(dict: Ref<'_, '_>, key: &[u8]) -> Option<String> {
    dict.get(key)
        .and_then(Ref::as_bytes)
        .map(|b| String::from_utf8_lossy(b).into_owned())
}

/// Parses an announce response body.
pub fn parse_announce(body: &[u8]) -> Result<AnnounceResponse, TrackerError> {
    let limits = Limits {
        max_depth: 20,
        max_nodes: 500_000,
    };
    let (doc, _) =
        arivi_bencode::parse_prefix(body, limits).map_err(|_| invalid("not bencoded"))?;
    let root = doc.root();
    if root.entries().is_none() {
        return Err(invalid("not a dictionary"));
    }
    if let Some(reason) = text(root, b"failure reason") {
        return Err(TrackerError::Failure(reason));
    }
    let mut peers = Vec::new();
    if let Some(value) = root.get(b"peers") {
        if let Some(bytes) = value.as_bytes() {
            compact_v4(bytes, &mut peers)?;
        } else if let Some(list) = value.list() {
            dictionary_peers(list, &mut peers);
        } else {
            return Err(invalid("peers has the wrong type"));
        }
    }
    if let Some(bytes) = root.get(b"peers6").and_then(Ref::as_bytes) {
        compact_v6(bytes, &mut peers)?;
    }
    let mut seen = HashSet::with_capacity(peers.len());
    peers.retain(|p| seen.insert(*p));

    Ok(AnnounceResponse {
        interval: seconds(
            root.get(b"interval").and_then(Ref::as_int),
            Some(DEFAULT_INTERVAL),
        )
        .unwrap_or_default(),
        min_interval: seconds(root.get(b"min interval").and_then(Ref::as_int), None),
        tracker_id: text(root, b"tracker id"),
        seeders: count(root, b"complete"),
        leechers: count(root, b"incomplete"),
        downloaded: count(root, b"downloaded"),
        peers,
        warning: text(root, b"warning message"),
        external_ip: root
            .get(b"external ip")
            .and_then(Ref::as_bytes)
            .and_then(external_ip),
    })
}

fn usable(addr: SocketAddr) -> bool {
    addr.port() != 0 && !addr.ip().is_unspecified()
}

pub(crate) fn compact_v4(bytes: &[u8], out: &mut Vec<SocketAddr>) -> Result<(), TrackerError> {
    let (entries, rest) = bytes.as_chunks::<6>();
    if !rest.is_empty() {
        return Err(invalid("peers length is not a multiple of 6"));
    }
    out.reserve(entries.len());
    out.extend(
        entries
            .iter()
            .map(|e| {
                SocketAddr::new(
                    Ipv4Addr::new(e[0], e[1], e[2], e[3]).into(),
                    u16::from_be_bytes([e[4], e[5]]),
                )
            })
            .filter(|a| usable(*a)),
    );
    Ok(())
}

pub(crate) fn compact_v6(bytes: &[u8], out: &mut Vec<SocketAddr>) -> Result<(), TrackerError> {
    let (entries, rest) = bytes.as_chunks::<18>();
    if !rest.is_empty() {
        return Err(invalid("peers6 length is not a multiple of 18"));
    }
    out.reserve(entries.len());
    for entry in entries {
        let mut ip = [0u8; 16];
        ip.copy_from_slice(&entry[..16]);
        let addr = SocketAddr::new(
            Ipv6Addr::from(ip).into(),
            u16::from_be_bytes([entry[16], entry[17]]),
        );
        if usable(addr) {
            out.push(addr);
        }
    }
    Ok(())
}

/// The old, non-compact form: a list of `{ip, port}` dictionaries. Entries whose `ip` is a host name are skipped.
fn dictionary_peers<'d, 'a: 'd>(
    list: impl Iterator<Item = Ref<'d, 'a>>,
    out: &mut Vec<SocketAddr>,
) {
    for entry in list {
        let ip = entry
            .get(b"ip")
            .and_then(Ref::as_str)
            .and_then(|s| s.parse::<IpAddr>().ok());
        let port = entry
            .get(b"port")
            .and_then(Ref::as_int)
            .and_then(|p| u16::try_from(p).ok());
        if let (Some(ip), Some(port)) = (ip, port) {
            let addr = SocketAddr::new(ip, port);
            if usable(addr) {
                out.push(addr);
            }
        }
    }
}

/// `external ip` is 4 or 16 raw bytes.
fn external_ip(bytes: &[u8]) -> Option<IpAddr> {
    match bytes.len() {
        4 => Some(IpAddr::from(<[u8; 4]>::try_from(bytes).ok()?)),
        16 => Some(IpAddr::from(<[u8; 16]>::try_from(bytes).ok()?)),
        _ => None,
    }
}

/// What a hash looks like after a server has treated its bytes as Latin-1 text and written that as
/// UTF-8, so every byte from 0x80 up becomes two. `bittorrent-tracker` (11.2.3) does this when it
/// builds the `files` dictionary of a scrape response. The key is accepted only when it is exactly
/// that transformation of a hash we asked about, so another torrent's entry is never taken for ours.
fn utf8_mangled(hash: &[u8; 20]) -> Vec<u8> {
    hash.iter()
        .map(|&b| char::from(b))
        .collect::<String>()
        .into_bytes()
}

/// Parses a scrape response, returning the entries for the requested info hashes the tracker knew.
pub fn parse_scrape(body: &[u8], requested: &[[u8; 20]]) -> Result<Vec<ScrapeEntry>, TrackerError> {
    let limits = Limits {
        max_depth: 20,
        max_nodes: 500_000,
    };
    let (doc, _) =
        arivi_bencode::parse_prefix(body, limits).map_err(|_| invalid("not bencoded"))?;
    let root = doc.root();
    if root.entries().is_none() {
        return Err(invalid("not a dictionary"));
    }
    if let Some(reason) = text(root, b"failure reason") {
        return Err(TrackerError::Failure(reason));
    }
    let files = root
        .get(b"files")
        .ok_or(invalid("scrape response has no files"))?;
    let mut out = Vec::new();
    for hash in requested {
        if let Some(entry) = files.get(hash).or_else(|| files.get(&utf8_mangled(hash))) {
            out.push(ScrapeEntry {
                info_hash: *hash,
                seeders: count(entry, b"complete").unwrap_or(0),
                leechers: count(entry, b"incomplete").unwrap_or(0),
                completed: count(entry, b"downloaded").unwrap_or(0),
            });
        }
    }
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn addr(s: &str) -> SocketAddr {
        s.parse().expect("address")
    }

    #[test]
    fn compact_response() {
        let body = b"d8:completei5e10:incompletei2e8:intervali900e12:min intervali60e5:peers12:\x01\x02\x03\x04\x1a\xe1\x7f\x00\x00\x01\x00\x50e";
        let r = parse_announce(body).expect("valid");
        assert_eq!(r.interval, Duration::from_secs(900));
        assert_eq!(r.min_interval, Some(Duration::from_secs(60)));
        assert_eq!((r.seeders, r.leechers), (Some(5), Some(2)));
        assert_eq!(r.peers, [addr("1.2.3.4:6881"), addr("127.0.0.1:80")]);
    }

    #[test]
    fn ipv6_and_dictionary_peers_and_extras() {
        let mut body = b"d11:external ip4:\x05\x06\x07\x08".to_vec();
        body.extend_from_slice(
            b"5:peersld2:ip7:1.2.3.44:porti80eed2:ip4:host4:porti81eed2:ip7:2.3.4.54:porti0eee",
        );
        body.extend_from_slice(b"6:peers618:");
        body.extend_from_slice(&[
            0x20, 0x01, 0x0d, 0xb8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0x1f, 0x90,
        ]);
        body.extend_from_slice(b"15:warning message3:hmm10:tracker id3:abce");
        let r = parse_announce(&body).expect("valid");
        assert_eq!(r.peers, [addr("1.2.3.4:80"), addr("[2001:db8::1]:8080")]);
        assert_eq!(r.external_ip, Some("5.6.7.8".parse().expect("ip")));
        assert_eq!(
            (r.warning.as_deref(), r.tracker_id.as_deref()),
            (Some("hmm"), Some("abc"))
        );
        assert_eq!(r.interval, Duration::from_secs(1800), "default interval");
    }

    #[test]
    fn duplicates_and_junk_peers_are_dropped() {
        let body = b"d5:peers24:\x01\x01\x01\x01\x00\x01\x01\x01\x01\x01\x00\x01\x00\x00\x00\x00\x00\x50\x09\x09\x09\x09\x00\x00e";
        assert_eq!(
            parse_announce(body).expect("valid").peers,
            [addr("1.1.1.1:1")]
        );
    }

    #[test]
    fn intervals_are_clamped() {
        let r = parse_announce(b"d8:intervali99999999999e12:min intervali-5ee").expect("valid");
        assert_eq!(
            (r.interval, r.min_interval),
            (Duration::from_secs(604_800), Some(Duration::ZERO))
        );
    }

    #[test]
    fn failures_and_garbage() {
        assert!(
            matches!(parse_announce(b"d14:failure reason9:not found5:peers0:e"), Err(TrackerError::Failure(m)) if m == "not found")
        );
        for bad in [
            &b""[..],
            b"i5e",
            b"<html>404</html>",
            b"d5:peersi5ee",
            b"d5:peers5:abcdee",
            b"d6:peers617:aaaaaaaaaaaaaaaaae",
        ] {
            assert!(parse_announce(bad).is_err(), "{bad:?}");
        }
        // trailing newline after the dictionary is tolerated
        assert!(parse_announce(b"d8:intervali60ee\n").is_ok());
    }

    #[test]
    fn scrape() {
        let hash = [7u8; 20];
        let mut body = b"d5:filesd20:".to_vec();
        body.extend_from_slice(&hash);
        body.extend_from_slice(b"d8:completei3e10:downloadedi9e10:incompletei1eeee");
        let entries = parse_scrape(&body, &[hash, [8; 20]]).expect("valid");
        assert_eq!(
            entries,
            [ScrapeEntry {
                info_hash: hash,
                seeders: 3,
                leechers: 1,
                completed: 9
            }]
        );
        assert!(parse_scrape(b"de", &[hash]).is_err());

        // A server that UTF-8 encodes the hash bytes: 0xd6 becomes c3 96 and so on.
        let high = [0xd6u8; 20];
        let mut body = b"d5:filesd40:".to_vec();
        body.extend(std::iter::repeat_n([0xc3u8, 0x96], 20).flatten());
        body.extend_from_slice(b"d8:completei1e10:downloadedi2e10:incompletei3eeee");
        assert_eq!(parse_scrape(&body, &[high]).expect("valid")[0].seeders, 1);
        assert!(
            parse_scrape(&body, &[[0xd7; 20]])
                .expect("valid")
                .is_empty(),
            "another hash does not match"
        );
        assert!(matches!(
            parse_scrape(b"d14:failure reason1:xe", &[hash]),
            Err(TrackerError::Failure(_))
        ));
    }
}

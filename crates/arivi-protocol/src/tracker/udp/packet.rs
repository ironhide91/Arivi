//! The UDP tracker protocol's packets (BEP 15), as pure functions on bytes.

use std::time::Duration;

use super::super::error::TrackerError;
use super::super::http::response::{compact_v4, compact_v6};
use super::super::types::{AnnounceEvent, AnnounceRequest, AnnounceResponse, ScrapeEntry};

/// The constant that starts every connect request.
pub const PROTOCOL_ID: i64 = 0x0417_2710_1980;
/// Connect.
pub const ACTION_CONNECT: u32 = 0;
/// Announce.
pub const ACTION_ANNOUNCE: u32 = 1;
/// Scrape.
pub const ACTION_SCRAPE: u32 = 2;
/// Error.
pub const ACTION_ERROR: u32 = 3;
/// Most torrents a scrape request can carry in one packet.
pub const MAX_SCRAPE_HASHES: usize = 74;

const MAX_INTERVAL: u64 = 7 * 24 * 60 * 60;

/// A decoded reply.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Response {
    /// The connection id to use in the next request.
    Connect(i64),
    /// An announce answer.
    Announce(AnnounceResponse),
    /// Counts in the order the hashes were requested: seeders, completed, leechers.
    Scrape(Vec<(u32, u32, u32)>),
    /// The tracker's error message.
    Error(String),
}

/// The 16-byte connect request.
pub fn connect_request(transaction_id: u32) -> [u8; 16] {
    let mut out = [0u8; 16];
    out[..8].copy_from_slice(&PROTOCOL_ID.to_be_bytes());
    out[8..12].copy_from_slice(&ACTION_CONNECT.to_be_bytes());
    out[12..].copy_from_slice(&transaction_id.to_be_bytes());
    out
}

fn event_code(event: AnnounceEvent) -> u32 {
    match event {
        AnnounceEvent::None => 0,
        AnnounceEvent::Completed => 1,
        AnnounceEvent::Started => 2,
        AnnounceEvent::Stopped => 3,
    }
}

/// The 98-byte announce request.
pub fn announce_request(
    connection_id: i64,
    transaction_id: u32,
    request: &AnnounceRequest,
) -> [u8; 98] {
    let mut out = [0u8; 98];
    out[..8].copy_from_slice(&connection_id.to_be_bytes());
    out[8..12].copy_from_slice(&ACTION_ANNOUNCE.to_be_bytes());
    out[12..16].copy_from_slice(&transaction_id.to_be_bytes());
    out[16..36].copy_from_slice(&request.info_hash);
    out[36..56].copy_from_slice(request.peer_id.as_bytes());
    out[56..64].copy_from_slice(&request.downloaded.to_be_bytes());
    out[64..72].copy_from_slice(&request.left.to_be_bytes());
    out[72..80].copy_from_slice(&request.uploaded.to_be_bytes());
    out[80..84].copy_from_slice(&event_code(request.event).to_be_bytes());
    // bytes 84..88: our IP address; 0 means "use the one you see"
    out[88..92].copy_from_slice(&request.key.to_be_bytes());
    let num_want = request
        .num_want
        .map_or(-1, |n| i32::try_from(n).unwrap_or(i32::MAX));
    out[92..96].copy_from_slice(&num_want.to_be_bytes());
    out[96..].copy_from_slice(&request.port.to_be_bytes());
    out
}

/// A scrape request for up to [`MAX_SCRAPE_HASHES`] torrents.
pub fn scrape_request(
    connection_id: i64,
    transaction_id: u32,
    info_hashes: &[[u8; 20]],
) -> Vec<u8> {
    let mut out = Vec::with_capacity(16 + 20 * info_hashes.len());
    out.extend_from_slice(&connection_id.to_be_bytes());
    out.extend_from_slice(&ACTION_SCRAPE.to_be_bytes());
    out.extend_from_slice(&transaction_id.to_be_bytes());
    for hash in info_hashes.iter().take(MAX_SCRAPE_HASHES) {
        out.extend_from_slice(hash);
    }
    out
}

/// Decodes a datagram. `Ok(None)` means it is not an answer to our transaction
/// (too short, or another transaction id) and should be ignored; an error means it is
/// ours but malformed. `ipv6` says how wide peer entries are (it follows the address
/// family of the tracker).
pub fn parse_response(
    buf: &[u8],
    transaction_id: u32,
    ipv6: bool,
) -> Result<Option<Response>, TrackerError> {
    let Some((head, body)) = buf.split_first_chunk::<8>() else {
        return Ok(None);
    };
    let action = u32::from_be_bytes([head[0], head[1], head[2], head[3]]);
    if u32::from_be_bytes([head[4], head[5], head[6], head[7]]) != transaction_id {
        return Ok(None);
    }
    let bad = |what| TrackerError::InvalidResponse(what);
    match action {
        ACTION_CONNECT => {
            let id: [u8; 8] = body
                .get(..8)
                .and_then(|b| b.try_into().ok())
                .ok_or(bad("short connect response"))?;
            Ok(Some(Response::Connect(i64::from_be_bytes(id))))
        }
        ACTION_ANNOUNCE => {
            let (fixed, peers_bytes) = body
                .split_first_chunk::<12>()
                .ok_or(bad("short announce response"))?;
            let word =
                |i: usize| u32::from_be_bytes([fixed[i], fixed[i + 1], fixed[i + 2], fixed[i + 3]]);
            let mut peers = Vec::new();
            if ipv6 {
                compact_v6(peers_bytes, &mut peers)?
            } else {
                compact_v4(peers_bytes, &mut peers)?
            }
            let mut seen = std::collections::HashSet::with_capacity(peers.len());
            peers.retain(|p| seen.insert(*p));
            Ok(Some(Response::Announce(AnnounceResponse {
                interval: Duration::from_secs(u64::from(word(0)).min(MAX_INTERVAL)),
                leechers: Some(word(4)),
                seeders: Some(word(8)),
                peers,
                ..AnnounceResponse::default()
            })))
        }
        ACTION_SCRAPE => {
            let (entries, rest) = body.as_chunks::<12>();
            if !rest.is_empty() {
                return Err(bad("scrape response length"));
            }
            let word =
                |e: &[u8; 12], i: usize| u32::from_be_bytes([e[i], e[i + 1], e[i + 2], e[i + 3]]);
            Ok(Some(Response::Scrape(
                entries
                    .iter()
                    .map(|e| (word(e, 0), word(e, 4), word(e, 8)))
                    .collect(),
            )))
        }
        ACTION_ERROR => Ok(Some(Response::Error(
            String::from_utf8_lossy(body).into_owned(),
        ))),
        _ => Err(bad("unknown action")),
    }
}

/// Pairs scrape counts with the hashes that were asked for.
pub fn scrape_entries(info_hashes: &[[u8; 20]], counts: &[(u32, u32, u32)]) -> Vec<ScrapeEntry> {
    info_hashes
        .iter()
        .zip(counts)
        .map(|(hash, &(seeders, completed, leechers))| ScrapeEntry {
            info_hash: *hash,
            seeders,
            leechers,
            completed,
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::wire::PeerId;

    fn request() -> AnnounceRequest {
        AnnounceRequest {
            info_hash: [0xab; 20],
            peer_id: PeerId::from_bytes(*b"-AR0100-abcdefghijkl"),
            port: 6881,
            uploaded: 7,
            downloaded: 8,
            left: 9,
            event: AnnounceEvent::Started,
            num_want: None,
            key: 0x0102_0304,
            tracker_id: None,
        }
    }

    #[test]
    fn connect_request_layout() {
        let p = connect_request(0xdead_beef);
        assert_eq!(p[..8], [0, 0, 4, 0x17, 0x27, 0x10, 0x19, 0x80]);
        assert_eq!(p[8..], [0, 0, 0, 0, 0xde, 0xad, 0xbe, 0xef]);
    }

    #[test]
    fn announce_request_layout() {
        let p = announce_request(-2, 5, &request());
        assert_eq!(p.len(), 98);
        assert_eq!(p[..8], (-2i64).to_be_bytes());
        assert_eq!(p[8..16], [0, 0, 0, 1, 0, 0, 0, 5]);
        assert_eq!(
            p[56..80],
            [
                0, 0, 0, 0, 0, 0, 0, 8, 0, 0, 0, 0, 0, 0, 0, 9, 0, 0, 0, 0, 0, 0, 0, 7
            ]
        );
        assert_eq!(p[80..84], [0, 0, 0, 2], "started is 2");
        assert_eq!(p[92..96], [0xff; 4], "num_want -1");
        assert_eq!(p[96..], [0x1a, 0xe1]);
    }

    #[test]
    fn responses() {
        let head = |action: u32, tid: u32| [action.to_be_bytes(), tid.to_be_bytes()].concat();
        let connect = [head(0, 9), 77i64.to_be_bytes().to_vec()].concat();
        assert_eq!(
            parse_response(&connect, 9, false),
            Ok(Some(Response::Connect(77)))
        );
        assert_eq!(
            parse_response(&connect, 10, false),
            Ok(None),
            "another transaction"
        );
        assert_eq!(parse_response(&[0; 7], 0, false), Ok(None));

        let announce = [
            head(1, 3),
            1800u32.to_be_bytes().to_vec(),
            4u32.to_be_bytes().to_vec(),
            2u32.to_be_bytes().to_vec(),
            vec![1, 2, 3, 4, 0x1a, 0xe1],
        ]
        .concat();
        let Ok(Some(Response::Announce(r))) = parse_response(&announce, 3, false) else {
            panic!("announce")
        };
        assert_eq!(
            (r.interval.as_secs(), r.leechers, r.seeders),
            (1800, Some(4), Some(2))
        );
        assert_eq!(r.peers, ["1.2.3.4:6881".parse().expect("addr")]);
        assert!(
            parse_response(&announce, 3, true).is_err(),
            "6 bytes are not an IPv6 peer"
        );

        let scrape = [
            head(2, 3),
            [1u32, 2, 3, 4, 5, 6]
                .iter()
                .flat_map(|n| n.to_be_bytes())
                .collect(),
        ]
        .concat();
        assert_eq!(
            parse_response(&scrape, 3, false),
            Ok(Some(Response::Scrape(vec![(1, 2, 3), (4, 5, 6)])))
        );

        let error = [head(3, 3), b"nope".to_vec()].concat();
        assert_eq!(
            parse_response(&error, 3, false),
            Ok(Some(Response::Error("nope".into())))
        );
        assert!(parse_response(&head(9, 3), 3, false).is_err());
        assert!(parse_response(&head(0, 3), 3, false).is_err());
        assert!(parse_response(&head(1, 3), 3, false).is_err());
    }

    #[test]
    fn scrape_helpers() {
        let hashes = [[1u8; 20], [2; 20]];
        let packet = scrape_request(5, 6, &hashes);
        assert_eq!(packet.len(), 16 + 40);
        assert_eq!(
            scrape_entries(&hashes, &[(1, 2, 3)]),
            [ScrapeEntry {
                info_hash: [1; 20],
                seeders: 1,
                completed: 2,
                leechers: 3
            }]
        );
        assert_eq!(
            scrape_request(5, 6, &vec![[0; 20]; 100]).len(),
            16 + 20 * MAX_SCRAPE_HASHES
        );
    }
}

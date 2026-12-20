//! The allowed-fast set (BEP 6): pieces a peer may request even while choked.

use std::net::IpAddr;

use arivi_core::PieceIndex;
use sha1::{Digest, Sha1};

/// Most hashing rounds tried, so a pathological request cannot loop for long.
const MAX_ROUNDS: usize = 1000;

/// Chooses up to `count` pieces to allow `peer` to request while choked.
///
/// Following BEP 6, the pieces come from repeatedly hashing the peer's address
/// (IPv4 masked to its /24, so peers on one network get the same set) followed by the
/// info hash, and reading the digest as five numbers modulo the piece count.
/// The BEP does not cover IPv6; the whole address is used, as libtorrent does.
/// If `count` covers every piece, all pieces are returned.
pub fn allowed_fast_set(
    peer: IpAddr,
    info_hash: &[u8; 20],
    num_pieces: u32,
    count: usize,
) -> Vec<PieceIndex> {
    if num_pieces == 0 || count == 0 {
        return Vec::new();
    }
    if count >= num_pieces as usize {
        return (0..num_pieces).map(PieceIndex::new).collect();
    }
    let mut seed = Vec::with_capacity(36);
    match peer {
        IpAddr::V4(ip) => {
            let [a, b, c, _] = ip.octets();
            seed.extend_from_slice(&[a, b, c, 0]);
        }
        IpAddr::V6(ip) => seed.extend_from_slice(&ip.octets()),
    }
    seed.extend_from_slice(info_hash);

    let mut set: Vec<PieceIndex> = Vec::with_capacity(count);
    let mut digest: [u8; 20] = Sha1::digest(&seed).into();
    for _ in 0..MAX_ROUNDS {
        for word in digest.chunks_exact(4) {
            let value = u32::from_be_bytes([word[0], word[1], word[2], word[3]]);
            let piece = PieceIndex::new(value % num_pieces);
            if !set.contains(&piece) {
                set.push(piece);
                if set.len() == count {
                    return set;
                }
            }
        }
        digest = Sha1::digest(digest).into();
    }
    set
}

#[cfg(test)]
mod tests {
    use super::*;

    fn pieces(set: &[PieceIndex]) -> Vec<u32> {
        set.iter().map(|p| p.get()).collect()
    }

    /// The worked example in BEP 6: 1313 pieces, peer 80.4.4.200, info hash of 0xaa bytes.
    #[test]
    fn bep6_example() {
        let ip: IpAddr = "80.4.4.200".parse().expect("address");
        let set = allowed_fast_set(ip, &[0xaa; 20], 1313, 7);
        assert_eq!(pieces(&set), [1059, 431, 808, 1217, 287, 376, 1188]);
        let nine = allowed_fast_set(ip, &[0xaa; 20], 1313, 9);
        assert_eq!(
            pieces(&nine),
            [1059, 431, 808, 1217, 287, 376, 1188, 353, 508]
        );
    }

    #[test]
    fn same_network_same_set() {
        let a = allowed_fast_set("80.4.4.1".parse().expect("ip"), &[1; 20], 500, 5);
        let b = allowed_fast_set("80.4.4.254".parse().expect("ip"), &[1; 20], 500, 5);
        let c = allowed_fast_set("80.4.5.1".parse().expect("ip"), &[1; 20], 500, 5);
        assert_eq!(a, b);
        assert_ne!(a, c);
    }

    #[test]
    fn edge_cases() {
        let ip: IpAddr = "::1".parse().expect("ip");
        assert!(allowed_fast_set(ip, &[0; 20], 0, 5).is_empty());
        assert!(allowed_fast_set(ip, &[0; 20], 100, 0).is_empty());
        assert_eq!(pieces(&allowed_fast_set(ip, &[0; 20], 3, 5)), [0, 1, 2]);
        let set = allowed_fast_set(ip, &[9; 20], 10, 9);
        assert_eq!(set.len(), 9);
        let mut unique = pieces(&set);
        unique.sort_unstable();
        unique.dedup();
        assert_eq!(unique.len(), 9);
    }
}

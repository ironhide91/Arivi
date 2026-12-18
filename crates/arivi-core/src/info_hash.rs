//! Torrent identities: SHA-1 (v1), SHA-256 (v2) or both (hybrid).

use std::fmt;

/// A hash string that could not be decoded.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
#[error("invalid info hash")]
pub struct InfoHashError;

macro_rules! hash_type {
    ($(#[$doc:meta])* $name:ident, $len:expr) => {
        $(#[$doc])*
        #[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash)]
        pub struct $name([u8; $len]);

        impl $name {
            /// Wraps raw hash bytes.
            pub const fn from_bytes(bytes: [u8; $len]) -> Self {
                Self(bytes)
            }

            /// The raw hash bytes.
            pub const fn as_bytes(&self) -> &[u8; $len] {
                &self.0
            }

            /// Decodes hexadecimal in either case.
            pub fn from_hex(text: &str) -> Result<Self, InfoHashError> {
                hex_decode(text).map(Self).ok_or(InfoHashError)
            }
        }

        impl fmt::Display for $name {
            fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
                self.0.iter().try_for_each(|b| write!(f, "{b:02x}"))
            }
        }

        impl fmt::Debug for $name {
            fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
                write!(f, concat!(stringify!($name), "({})"), self)
            }
        }
    };
}

hash_type!(
    /// The SHA-1 identity of a v1 torrent.
    InfoHashV1, 20
);
hash_type!(
    /// The SHA-256 identity of a v2 torrent.
    InfoHashV2, 32
);

impl InfoHashV1 {
    /// Decodes the 32-character base32 form (RFC 4648, any case) that old magnet links use.
    pub fn from_base32(text: &str) -> Result<Self, InfoHashError> {
        let mut out = [0u8; 20];
        if text.len() != 32 {
            return Err(InfoHashError);
        }
        let (mut buffer, mut bits, mut next) = (0u32, 0u32, 0usize);
        for byte in text.bytes() {
            let value = match byte {
                b'A'..=b'Z' => byte - b'A',
                b'a'..=b'z' => byte - b'a',
                b'2'..=b'7' => byte - b'2' + 26,
                _ => return Err(InfoHashError),
            };
            buffer = (buffer << 5) | u32::from(value);
            bits += 5;
            if bits >= 8 {
                bits -= 8;
                // `bits < 8` after subtracting, so the shifted value fits one byte.
                out[next] = (buffer >> bits) as u8;
                buffer &= (1 << bits) - 1;
                next += 1;
            }
        }
        Ok(Self(out))
    }
}

fn hex_decode<const N: usize>(text: &str) -> Option<[u8; N]> {
    let digits = text.as_bytes();
    if digits.len() != N * 2 {
        return None;
    }
    let mut out = [0u8; N];
    for (byte, pair) in out.iter_mut().zip(digits.chunks_exact(2)) {
        let high = char::from(pair[0]).to_digit(16)?;
        let low = char::from(pair[1]).to_digit(16)?;
        *byte = (high * 16 + low) as u8;
    }
    Some(out)
}

/// The identity of a torrent.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum InfoHash {
    /// A v1 torrent.
    V1(InfoHashV1),
    /// A v2-only torrent.
    V2(InfoHashV2),
    /// A hybrid torrent, reachable by either hash.
    Hybrid {
        /// The v1 hash.
        v1: InfoHashV1,
        /// The v2 hash.
        v2: InfoHashV2,
    },
}

impl InfoHash {
    /// The v1 hash, if there is one.
    pub fn v1(&self) -> Option<InfoHashV1> {
        match *self {
            Self::V1(v1) | Self::Hybrid { v1, .. } => Some(v1),
            Self::V2(_) => None,
        }
    }

    /// The v2 hash, if there is one.
    pub fn v2(&self) -> Option<InfoHashV2> {
        match *self {
            Self::V2(v2) | Self::Hybrid { v2, .. } => Some(v2),
            Self::V1(_) => None,
        }
    }

    /// The 20 bytes used on the wire, in handshakes, trackers and the DHT:
    /// the v1 hash, or for v2-only torrents the first 20 bytes of the v2 hash.
    pub fn swarm_id(&self) -> [u8; 20] {
        match self {
            Self::V1(v1) | Self::Hybrid { v1, .. } => *v1.as_bytes(),
            Self::V2(v2) => {
                let mut id = [0u8; 20];
                id.copy_from_slice(&v2.as_bytes()[..20]);
                id
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const HEX: &str = "0123456789abcdef0123456789abcdef01234567";

    #[test]
    fn hex_round_trip() {
        let hash = InfoHashV1::from_hex(HEX).expect("valid");
        assert_eq!(hash.to_string(), HEX);
        assert_eq!(InfoHashV1::from_hex(&HEX.to_uppercase()), Ok(hash));
    }

    #[test]
    fn hex_rejects_bad_input() {
        for bad in [
            "",
            "zz",
            &HEX[1..],
            &format!("{HEX}0"),
            &HEX.replace('0', "g"),
            "é",
        ] {
            assert!(InfoHashV1::from_hex(bad).is_err(), "{bad:?}");
        }
    }

    #[test]
    fn base32_matches_hex() {
        // RFC 4648: 20 zero bytes encode as 32 'A'; 0xFF bytes as 32 '7'.
        assert_eq!(
            InfoHashV1::from_base32(&"A".repeat(32)),
            Ok(InfoHashV1::from_bytes([0; 20]))
        );
        assert_eq!(
            InfoHashV1::from_base32(&"7".repeat(32)),
            Ok(InfoHashV1::from_bytes([0xff; 20]))
        );
        // "MFRGGZDF..." is "abcde" in base32; the hash starts with those bytes.
        let hash = InfoHashV1::from_base32("MFRGGZDFMZTWQ2LKNNWG23TPOBYXE43U").expect("valid");
        assert_eq!(&hash.as_bytes()[..5], b"abcde");
        assert_eq!(
            InfoHashV1::from_base32("mfrggzdfmztwq2lknnwg23tpobyxe43u"),
            Ok(hash)
        );
        assert!(InfoHashV1::from_base32("1".repeat(32).as_str()).is_err());
        assert!(InfoHashV1::from_base32("A").is_err());
    }

    #[test]
    fn swarm_id_of_v2_is_truncated() {
        let mut bytes = [0u8; 32];
        bytes.iter_mut().enumerate().for_each(|(i, b)| *b = i as u8);
        let id = InfoHash::V2(InfoHashV2::from_bytes(bytes)).swarm_id();
        assert_eq!(id[..], bytes[..20]);
    }
}

use std::fmt;

/// The 20 bytes a peer calls itself.
#[derive(Clone, Copy, PartialEq, Eq, Hash)]
pub struct PeerId([u8; 20]);

impl PeerId {
    /// Wraps raw bytes.
    pub const fn from_bytes(bytes: [u8; 20]) -> Self {
        Self(bytes)
    }

    /// The raw bytes.
    pub const fn as_bytes(&self) -> &[u8; 20] {
        &self.0
    }

    /// An Azureus-style id (BEP 20): `-`, two client letters, four version digits, `-`,
    /// then 12 random bytes. The caller supplies the randomness.
    pub fn azureus(client: [u8; 2], version: [u8; 4], random: [u8; 12]) -> Self {
        let mut id = [0u8; 20];
        id[0] = b'-';
        id[1..3].copy_from_slice(&client);
        id[3..7].copy_from_slice(&version);
        id[7] = b'-';
        id[8..].copy_from_slice(&random);
        Self(id)
    }

    /// The client letters and version digits of an Azureus-style id, e.g. `("AR", "0100")`.
    pub fn client(&self) -> Option<(&str, &str)> {
        let id = &self.0;
        let shaped =
            id[0] == b'-' && id[7] == b'-' && id[1..7].iter().all(u8::is_ascii_alphanumeric);
        if !shaped {
            return None;
        }
        Some((
            std::str::from_utf8(&id[1..3]).ok()?,
            std::str::from_utf8(&id[3..7]).ok()?,
        ))
    }
}

impl fmt::Debug for PeerId {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "PeerId({self})")
    }
}

impl fmt::Display for PeerId {
    /// Printable ASCII as is, anything else as `.`.
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        self.0.iter().try_for_each(|&b| {
            let c = if b.is_ascii_graphic() {
                char::from(b)
            } else {
                '.'
            };
            write!(f, "{c}")
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn azureus_layout_and_parsing() {
        let id = PeerId::azureus(*b"AR", *b"0100", *b"abcdefghijkl");
        assert_eq!(id.as_bytes(), b"-AR0100-abcdefghijkl");
        assert_eq!(id.client(), Some(("AR", "0100")));
        assert_eq!(PeerId::from_bytes([0; 20]).client(), None);
        assert_eq!(PeerId::from_bytes(*b"M4-0-2--abcdefghijkl").client(), None);
    }

    #[test]
    fn display_hides_binary() {
        let mut raw = *b"-AR0100-abcdefghijkl";
        raw[8] = 0;
        raw[9] = 0xff;
        assert_eq!(PeerId::from_bytes(raw).to_string(), "-AR0100-..cdefghijkl");
    }
}

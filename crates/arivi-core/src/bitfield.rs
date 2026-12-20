//! Which pieces someone has.

use crate::types::PieceIndex;

/// A fixed-size set of pieces, stored as on the wire: one bit per piece, the first
/// piece in the highest bit of the first byte (BEP 3).
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Bitfield {
    bytes: Vec<u8>,
    len: u32,
    count: u32,
}

/// Why wire bytes are not a valid bitfield.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
#[non_exhaustive]
pub enum BitfieldError {
    /// The byte length does not match the number of pieces.
    #[error("bitfield has the wrong length")]
    WrongLength,
    /// Bits beyond the last piece are set.
    #[error("bitfield has spare bits set")]
    SpareBitsSet,
}

impl Bitfield {
    /// No pieces.
    pub fn none(len: u32) -> Self {
        Self {
            bytes: vec![0; Self::byte_len(len)],
            len,
            count: 0,
        }
    }

    /// All pieces.
    pub fn all(len: u32) -> Self {
        let mut bytes = vec![0xff; Self::byte_len(len)];
        Self::clear_spare_bits(&mut bytes, len);
        Self {
            bytes,
            len,
            count: len,
        }
    }

    /// Reads the payload of a `bitfield` message. The length must be exactly
    /// `ceil(len / 8)` and the spare bits zero, as the BEP requires.
    pub fn from_wire(payload: &[u8], len: u32) -> Result<Self, BitfieldError> {
        if payload.len() != Self::byte_len(len) {
            return Err(BitfieldError::WrongLength);
        }
        let mut bytes = payload.to_vec();
        let before = bytes.clone();
        Self::clear_spare_bits(&mut bytes, len);
        if bytes != before {
            return Err(BitfieldError::SpareBitsSet);
        }
        let count = bytes.iter().map(|b| b.count_ones()).sum();
        Ok(Self { bytes, len, count })
    }

    /// Like [`Bitfield::from_wire`], but silently clears spare bits instead of rejecting
    /// them. Real clients sometimes get this wrong, and libtorrent ignores them too.
    pub fn from_wire_lenient(payload: &[u8], len: u32) -> Result<Self, BitfieldError> {
        if payload.len() != Self::byte_len(len) {
            return Err(BitfieldError::WrongLength);
        }
        let mut bytes = payload.to_vec();
        Self::clear_spare_bits(&mut bytes, len);
        let count = bytes.iter().map(|b| b.count_ones()).sum();
        Ok(Self { bytes, len, count })
    }

    fn byte_len(len: u32) -> usize {
        (len as usize).div_ceil(8)
    }

    fn clear_spare_bits(bytes: &mut [u8], len: u32) {
        let spare = (len % 8) as usize;
        if spare != 0
            && let Some(last) = bytes.last_mut()
        {
            *last &= 0xff << (8 - spare);
        }
    }

    /// The number of pieces in the torrent.
    pub fn len(&self) -> u32 {
        self.len
    }

    /// True for a torrent with no pieces.
    pub fn is_empty(&self) -> bool {
        self.len == 0
    }

    /// How many pieces are set.
    pub fn count(&self) -> u32 {
        self.count
    }

    /// Whether every piece is set.
    pub fn is_complete(&self) -> bool {
        self.count == self.len
    }

    /// Whether a piece is set; `false` past the end.
    pub fn get(&self, piece: PieceIndex) -> bool {
        let index = piece.as_usize();
        piece.get() < self.len && self.bytes[index / 8] & (0x80 >> (index % 8)) != 0
    }

    /// Sets a piece; returns whether it was newly set. Out of range does nothing.
    pub fn set(&mut self, piece: PieceIndex) -> bool {
        if piece.get() >= self.len || self.get(piece) {
            return false;
        }
        let index = piece.as_usize();
        self.bytes[index / 8] |= 0x80 >> (index % 8);
        self.count += 1;
        true
    }

    /// The wire form.
    pub fn as_bytes(&self) -> &[u8] {
        &self.bytes
    }

    /// The pieces that are set, in order.
    pub fn iter_set(&self) -> impl Iterator<Item = PieceIndex> + '_ {
        (0..self.len).map(PieceIndex::new).filter(|p| self.get(*p))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn wire_order_is_most_significant_bit_first() {
        let mut bits = Bitfield::none(10);
        bits.set(PieceIndex::new(0));
        bits.set(PieceIndex::new(9));
        assert_eq!(bits.as_bytes(), [0b1000_0000, 0b0100_0000]);
        assert_eq!(bits.count(), 2);
        assert!(bits.get(PieceIndex::new(9)) && !bits.get(PieceIndex::new(10)));
    }

    #[test]
    fn all_leaves_spare_bits_clear() {
        let bits = Bitfield::all(10);
        assert_eq!(bits.as_bytes(), [0xff, 0b1100_0000]);
        assert!(bits.is_complete());
        assert_eq!(Bitfield::from_wire(bits.as_bytes(), 10), Ok(bits));
    }

    #[test]
    fn rejects_bad_wire_bytes() {
        assert_eq!(
            Bitfield::from_wire(&[0xff], 10),
            Err(BitfieldError::WrongLength)
        );
        assert_eq!(
            Bitfield::from_wire(&[0xff, 0xff], 10),
            Err(BitfieldError::SpareBitsSet)
        );
        assert_eq!(Bitfield::from_wire(&[], 0).map(|b| b.is_empty()), Ok(true));
    }

    #[test]
    fn lenient_reading_clears_spare_bits() {
        let bits = Bitfield::from_wire_lenient(&[0xff, 0xff], 10).expect("right length");
        assert_eq!(bits.as_bytes(), [0xff, 0b1100_0000]);
        assert_eq!(bits.count(), 10);
        assert_eq!(
            Bitfield::from_wire_lenient(&[0xff], 10),
            Err(BitfieldError::WrongLength)
        );
    }

    #[test]
    fn set_reports_changes_and_ignores_out_of_range() {
        let mut bits = Bitfield::none(3);
        assert!(bits.set(PieceIndex::new(1)));
        assert!(!bits.set(PieceIndex::new(1)));
        assert!(!bits.set(PieceIndex::new(3)));
        assert_eq!(
            bits.iter_set().map(PieceIndex::get).collect::<Vec<_>>(),
            [1]
        );
    }
}

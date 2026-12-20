//! Piece and block arithmetic.

use crate::types::{BLOCK_SIZE, PieceIndex};

/// A request for part of a piece, as sent in `request`, `cancel` and `reject` messages.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct BlockRequest {
    /// The piece.
    pub piece: PieceIndex,
    /// Where in the piece the block starts.
    pub begin: u32,
    /// How many bytes.
    pub length: u32,
}

/// Largest piece length libtorrent accepts: `(2^15 - 1)` blocks.
pub const MAX_PIECE_LENGTH: u32 = ((1 << 15) - 1) * BLOCK_SIZE;
/// Largest number of pieces libtorrent accepts.
pub const MAX_PIECES: u32 = (1 << 30) - 1;

/// Why a layout is not valid.
#[derive(Debug, Clone, Copy, PartialEq, Eq, thiserror::Error)]
#[non_exhaustive]
pub enum LayoutError {
    /// Zero or too large.
    #[error("invalid piece length")]
    PieceLength,
    /// Zero bytes of content.
    #[error("torrent has no content")]
    Empty,
    /// More pieces than supported.
    #[error("too many pieces")]
    TooManyPieces,
}

/// How a torrent's content is cut into pieces and blocks.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct PieceLayout {
    piece_length: u32,
    total_length: u64,
    num_pieces: u32,
}

impl PieceLayout {
    /// Validates and builds a layout.
    pub fn new(piece_length: u32, total_length: u64) -> Result<Self, LayoutError> {
        if piece_length == 0 || piece_length > MAX_PIECE_LENGTH {
            return Err(LayoutError::PieceLength);
        }
        if total_length == 0 {
            return Err(LayoutError::Empty);
        }
        let pieces = total_length.div_ceil(u64::from(piece_length));
        let num_pieces = u32::try_from(pieces)
            .ok()
            .filter(|&n| n <= MAX_PIECES)
            .ok_or(LayoutError::TooManyPieces)?;
        Ok(Self {
            piece_length,
            total_length,
            num_pieces,
        })
    }

    /// The nominal piece length.
    pub fn piece_length(&self) -> u32 {
        self.piece_length
    }

    /// The content size in bytes.
    pub fn total_length(&self) -> u64 {
        self.total_length
    }

    /// The number of pieces.
    pub fn num_pieces(&self) -> u32 {
        self.num_pieces
    }

    /// Where a piece starts in the content.
    pub fn piece_offset(&self, piece: PieceIndex) -> Option<u64> {
        (piece.get() < self.num_pieces)
            .then(|| u64::from(piece.get()) * u64::from(self.piece_length))
    }

    /// The size of a piece; the last one is usually shorter.
    pub fn piece_size(&self, piece: PieceIndex) -> Option<u32> {
        let offset = self.piece_offset(piece)?;
        // The remainder is at most `piece_length`, so it fits in u32.
        Some((self.total_length - offset).min(u64::from(self.piece_length)) as u32)
    }

    /// The number of 16 KiB blocks in a piece.
    pub fn blocks_in_piece(&self, piece: PieceIndex) -> Option<u32> {
        self.piece_size(piece).map(|size| size.div_ceil(BLOCK_SIZE))
    }

    /// The size of one block; the last block of a piece may be short.
    pub fn block_size(&self, piece: PieceIndex, block: u32) -> Option<u32> {
        let size = self.piece_size(piece)?;
        let start = block.checked_mul(BLOCK_SIZE)?;
        (start < size).then(|| (size - start).min(BLOCK_SIZE))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn last_piece_is_short() {
        let layout = PieceLayout::new(32 * 1024, 100_000).expect("valid");
        assert_eq!(layout.num_pieces(), 4);
        assert_eq!(layout.piece_size(PieceIndex::new(0)), Some(32768));
        assert_eq!(
            layout.piece_size(PieceIndex::new(3)),
            Some(100_000 - 3 * 32768)
        );
        assert_eq!(layout.piece_size(PieceIndex::new(4)), None);
        assert_eq!(layout.blocks_in_piece(PieceIndex::new(3)), Some(1));
        assert_eq!(layout.block_size(PieceIndex::new(3), 0), Some(1696));
        assert_eq!(layout.block_size(PieceIndex::new(0), 1), Some(16384));
        assert_eq!(layout.block_size(PieceIndex::new(0), 2), None);
    }

    #[test]
    fn rejects_bad_layouts() {
        assert_eq!(PieceLayout::new(0, 1), Err(LayoutError::PieceLength));
        assert_eq!(
            PieceLayout::new(MAX_PIECE_LENGTH + 1, 1),
            Err(LayoutError::PieceLength)
        );
        assert_eq!(PieceLayout::new(1, 0), Err(LayoutError::Empty));
        assert_eq!(
            PieceLayout::new(1, u64::MAX),
            Err(LayoutError::TooManyPieces)
        );
    }
}

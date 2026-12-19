//! Checking pieces against the hashes in the torrent.

use arivi_core::PieceIndex;
use sha1::{Digest, Sha1};

use crate::error::StorageError;
use crate::piece_storage::Storage;

/// The outcome of hashing a piece.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum PieceVerdict {
    /// The data is complete and correct.
    Verified,
    /// The data is there but wrong, or only partly written: a gap in a sparse
    /// file reads as zeros.
    Mismatch,
    /// A file holding part of the piece does not exist or is too short.
    Incomplete,
}

impl Storage {
    /// Hashes a piece and compares it with the torrent's hash.
    pub fn verify_piece(&self, piece: PieceIndex) -> Result<PieceVerdict, StorageError> {
        self.verify_piece_with(piece, &mut Vec::new())
    }

    /// Like [`Storage::verify_piece`], reusing `scratch` so repeated checks allocate nothing.
    /// The piece is read in chunks, so even a 500 MiB piece needs only one chunk of memory.
    pub fn verify_piece_with(
        &self,
        piece: PieceIndex,
        scratch: &mut Vec<u8>,
    ) -> Result<PieceVerdict, StorageError> {
        let layout = self.map().layout();
        let size = layout.piece_size(piece).ok_or(StorageError::OutOfRange)? as usize;
        let expected = self
            .info()
            .piece_hash(piece)
            .ok_or(StorageError::OutOfRange)?;
        let chunk = size.min(self.hash_chunk_size());
        if scratch.len() < chunk {
            scratch.resize(chunk, 0);
        }
        let mut hasher = Sha1::new();
        let mut done = 0;
        while done < size {
            let n = chunk.min(size - done);
            match self.read_block(piece, done as u32, &mut scratch[..n]) {
                Ok(()) => {}
                Err(StorageError::FileMissing(_) | StorageError::ShortFile(_)) => {
                    return Ok(PieceVerdict::Incomplete);
                }
                Err(e) => return Err(e),
            }
            hasher.update(&scratch[..n]);
            done += n;
        }
        let digest: [u8; 20] = hasher.finalize().into();
        Ok(if digest == *expected {
            PieceVerdict::Verified
        } else {
            PieceVerdict::Mismatch
        })
    }
}

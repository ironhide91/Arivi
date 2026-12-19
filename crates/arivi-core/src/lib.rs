//! Domain types and torrent metadata.

#![forbid(unsafe_code)]

mod info_hash;
mod metadata;
mod path;
mod piece;
mod torrent;
mod types;

pub use info_hash::{InfoHash, InfoHashError, InfoHashV1, InfoHashV2};
pub use metadata::{FileEntry, FileFlags, Info, Limits, TorrentError};
pub use path::{CaseRule, TorrentPath, resolve_conflicts};
pub use piece::{LayoutError, MAX_PIECE_LENGTH, MAX_PIECES, PieceLayout};
pub use torrent::Torrent;
pub use types::{BLOCK_SIZE, FileIndex, FilePriorities, FilePriority, PieceIndex};

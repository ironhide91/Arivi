//! File mapping, disk I/O and hash verification.
//!
//! [`Storage`] is the blocking core: it maps pieces onto files, reads and writes
//! blocks, and verifies pieces. [`DiskIo`] runs it on dedicated threads for async
//! callers. Nothing here touches the network.

#![forbid(unsafe_code)]

mod disk_io;
mod error;
mod file_pool;
mod file_storage;
mod hash_check;
mod piece_storage;
mod platform;
mod positional;

pub use disk_io::{Completion, DiskConfig, DiskIo, TorrentDisk};
pub use error::StorageError;
pub use file_storage::{DiskPaths, FileMap, FileSlice, Slices};
pub use hash_check::PieceVerdict;
pub use piece_storage::{Allocation, Storage, StorageConfig};
pub use platform::Platform;

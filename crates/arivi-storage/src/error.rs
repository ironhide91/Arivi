use std::io;
use std::path::PathBuf;

/// What can go wrong on disk.
#[derive(Debug, thiserror::Error)]
#[non_exhaustive]
pub enum StorageError {
    /// An operating-system error.
    #[error("{op} {}: {source}", .path.display())]
    Io {
        /// What was being done: "open", "read", "write"...
        op: &'static str,
        /// The file involved.
        path: PathBuf,
        /// The underlying error.
        #[source]
        source: io::Error,
    },
    /// A request reaches outside the piece or torrent.
    #[error("range outside the piece")]
    OutOfRange,
    /// The file does not exist (yet).
    #[error("file is missing: {}", .0.display())]
    FileMissing(PathBuf),
    /// The file exists but ends before the data we need.
    #[error("file is shorter than expected: {}", .0.display())]
    ShortFile(PathBuf),
    /// A torrent path that cannot be turned into a file name.
    #[error("unusable file path in torrent: {0}")]
    InvalidPath(String),
    /// The disk service has been shut down.
    #[error("disk service is shut down")]
    Closed,
}

impl StorageError {
    pub(crate) fn io(op: &'static str, path: PathBuf, source: io::Error) -> Self {
        Self::Io { op, path, source }
    }
}

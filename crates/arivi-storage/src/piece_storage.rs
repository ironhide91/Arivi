//! Reading and writing a torrent's content on disk.

use std::fs::{self, File, OpenOptions};
use std::io;
use std::path::{Path, PathBuf};
use std::sync::Arc;

use arivi_core::{FileIndex, FilePriorities, FilePriority, Info, PieceIndex};

use crate::error::StorageError;
use crate::file_pool::FilePool;
use crate::file_storage::{DiskPaths, FileMap};
use crate::platform::Platform;
use crate::positional;

/// How files get their space.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Allocation {
    /// Files start empty and grow as data arrives (libtorrent's default).
    Sparse,
    /// Files are set to their final size when created.
    Full,
}

/// Tunable behaviour of a [`Storage`].
#[derive(Debug, Clone, Copy)]
pub struct StorageConfig {
    /// Most files kept open at once.
    pub max_open_files: usize,
    /// Sparse or full allocation.
    pub allocation: Allocation,
    /// How much is read at a time when hashing a piece.
    pub hash_chunk_size: usize,
    /// File naming rules; the platform being run on by default.
    pub platform: Platform,
}

impl Default for StorageConfig {
    fn default() -> Self {
        Self {
            max_open_files: 40,
            allocation: Allocation::Sparse,
            hash_chunk_size: 256 * 1024,
            platform: Platform::current(),
        }
    }
}

/// A torrent's files on disk. All methods are blocking and may be called from
/// several threads; async code goes through [`crate::DiskIo`].
pub struct Storage {
    info: Arc<Info>,
    map: FileMap,
    paths: DiskPaths,
    pool: FilePool,
    config: StorageConfig,
}

impl std::fmt::Debug for Storage {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("Storage")
            .field("root", &self.paths.root())
            .field("open_files", &self.pool.len())
            .finish_non_exhaustive()
    }
}

impl Storage {
    /// Prepares storage below `root`. Nothing is created on disk until
    /// [`Storage::initialize`] or the first write.
    pub fn new(
        info: Arc<Info>,
        root: impl AsRef<Path>,
        config: StorageConfig,
    ) -> Result<Self, StorageError> {
        let map = FileMap::new(&info);
        let paths = DiskPaths::new(&info, root, config.platform)?;
        Ok(Self {
            map,
            paths,
            pool: FilePool::new(config.max_open_files),
            config,
            info,
        })
    }

    /// The torrent metadata.
    pub fn info(&self) -> &Arc<Info> {
        &self.info
    }

    /// The piece to file mapping.
    pub fn map(&self) -> &FileMap {
        &self.map
    }

    /// The on-disk paths.
    pub fn paths(&self) -> &DiskPaths {
        &self.paths
    }

    pub(crate) fn hash_chunk_size(&self) -> usize {
        self.config.hash_chunk_size.max(4096)
    }

    /// How many files are open right now.
    pub fn open_file_count(&self) -> usize {
        self.pool.len()
    }

    /// Creates the empty files and, with [`Allocation::Full`], the full-size files that
    /// are wanted. Files with `SKIP` priority, padding and symbolic links are never created.
    pub fn initialize(&self, priorities: &FilePriorities) -> Result<(), StorageError> {
        for (index, file) in self.info.files().iter().enumerate() {
            let flags = file.flags();
            let index = FileIndex::new(index as u32);
            if flags.pad
                || flags.symlink
                || priorities.get(index).unwrap_or_default() == FilePriority::SKIP
            {
                continue;
            }
            if file.length() == 0 || self.config.allocation == Allocation::Full {
                self.handle(index, true)?;
            }
        }
        Ok(())
    }

    /// Writes `data` at `offset` into `piece`, creating files and directories as needed.
    pub fn write_block(
        &self,
        piece: PieceIndex,
        offset: u32,
        data: &[u8],
    ) -> Result<(), StorageError> {
        let len = u32::try_from(data.len()).map_err(|_| StorageError::OutOfRange)?;
        for slice in self.map.slices(piece, offset, len)? {
            if slice.pad {
                continue;
            }
            let file = self.handle(slice.file, true)?;
            let part = &data[slice.buffer_offset as usize..][..slice.len as usize];
            positional::write_all_at(&file, part, slice.file_offset)
                .map_err(|e| self.file_error("write", slice.file, e))?;
        }
        Ok(())
    }

    /// Fills `buf` from `offset` in `piece`. Padding reads as zeros; a missing or
    /// short file is an error.
    pub fn read_block(
        &self,
        piece: PieceIndex,
        offset: u32,
        buf: &mut [u8],
    ) -> Result<(), StorageError> {
        let len = u32::try_from(buf.len()).map_err(|_| StorageError::OutOfRange)?;
        for slice in self.map.slices(piece, offset, len)? {
            let part = &mut buf[slice.buffer_offset as usize..][..slice.len as usize];
            if slice.pad {
                part.fill(0);
                continue;
            }
            let file = self.handle(slice.file, false)?;
            let read = positional::read_full_at(&file, part, slice.file_offset)
                .map_err(|e| self.file_error("read", slice.file, e))?;
            if read < part.len() {
                return Err(StorageError::ShortFile(self.full_path(slice.file)));
            }
        }
        Ok(())
    }

    /// Flushes data of all open files to disk.
    pub fn flush(&self) -> Result<(), StorageError> {
        for file in self.pool.handles() {
            file.sync_data()
                .map_err(|e| StorageError::io("sync", self.paths.root().to_owned(), e))?;
        }
        Ok(())
    }

    /// Closes every open file.
    pub fn close_files(&self) {
        self.pool.clear();
    }

    fn full_path(&self, file: FileIndex) -> PathBuf {
        self.paths.full_path(file).unwrap_or_default()
    }

    fn file_error(&self, op: &'static str, file: FileIndex, source: io::Error) -> StorageError {
        StorageError::io(op, self.full_path(file), source)
    }

    /// An open handle; `create` allows creating the file and its directories.
    fn handle(&self, file: FileIndex, create: bool) -> Result<Arc<File>, StorageError> {
        self.pool.get_or_open(file.get(), || {
            let path = self.full_path(file);
            let length = self.info.file(file).map_or(0, |f| f.length());
            let full = (create && self.config.allocation == Allocation::Full).then_some(length);
            open_file(&path, create, full).map_err(|source| match source.kind() {
                io::ErrorKind::NotFound if !create => StorageError::FileMissing(path),
                _ => StorageError::io("open", path, source),
            })
        })
    }
}

fn open_file(path: &Path, create: bool, full_length: Option<u64>) -> io::Result<File> {
    let mut options = OpenOptions::new();
    options.read(true).write(true);
    if create {
        if let Some(dir) = path.parent() {
            fs::create_dir_all(dir)?;
        }
        options.create(true);
    }
    let file = match options.open(path) {
        Ok(file) => file,
        // Seeding from read-only media only needs reading.
        Err(e) if !create && e.kind() == io::ErrorKind::PermissionDenied => File::open(path)?,
        Err(e) => return Err(e),
    };
    if let Some(length) = full_length
        && file.metadata()?.len() < length
    {
        file.set_len(length)?;
    }
    Ok(file)
}

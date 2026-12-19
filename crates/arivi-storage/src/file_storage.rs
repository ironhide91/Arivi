//! Where each byte of a torrent lives: piece to file mapping and on-disk paths.

use std::ops::RangeInclusive;
use std::path::{Path, PathBuf};

use arivi_core::{
    FileIndex, FilePriorities, FilePriority, Info, PieceIndex, PieceLayout, TorrentPath,
    resolve_conflicts,
};

use crate::error::StorageError;
use crate::platform::Platform;

/// A part of a read or write that falls inside one file.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct FileSlice {
    /// The file.
    pub file: FileIndex,
    /// Where in the file the slice starts.
    pub file_offset: u64,
    /// Length of the slice; never zero.
    pub len: u32,
    /// Where the slice starts in the caller's buffer.
    pub buffer_offset: u32,
    /// Padding: reads give zeros, writes are dropped.
    pub pad: bool,
}

#[derive(Debug, Clone, Copy)]
struct FileSpan {
    start: u64,
    end: u64,
    pad: bool,
}

/// Maps ranges of pieces onto files. Built once per torrent; lookups need no allocation.
#[derive(Debug, Clone)]
pub struct FileMap {
    layout: PieceLayout,
    files: Vec<FileSpan>,
}

impl FileMap {
    /// Builds the map from torrent metadata.
    pub fn new(info: &Info) -> Self {
        let files = info
            .files()
            .iter()
            .map(|f| FileSpan {
                start: f.offset(),
                end: f.offset() + f.length(),
                pad: f.flags().pad,
            })
            .collect();
        Self {
            layout: *info.layout(),
            files,
        }
    }

    /// Piece geometry.
    pub fn layout(&self) -> &PieceLayout {
        &self.layout
    }

    /// The files covering `len` bytes starting `offset` bytes into `piece`.
    /// Finding the first file takes O(log files); each further file is O(1).
    pub fn slices(
        &self,
        piece: PieceIndex,
        offset: u32,
        len: u32,
    ) -> Result<Slices<'_>, StorageError> {
        let piece_size = self
            .layout
            .piece_size(piece)
            .ok_or(StorageError::OutOfRange)?;
        if u64::from(offset) + u64::from(len) > u64::from(piece_size) {
            return Err(StorageError::OutOfRange);
        }
        let start = self
            .layout
            .piece_offset(piece)
            .ok_or(StorageError::OutOfRange)?
            + u64::from(offset);
        // Files are contiguous, so their end offsets never decrease.
        let first = self.files.partition_point(|f| f.end <= start);
        Ok(Slices {
            map: self,
            next_file: first,
            position: start,
            end: start + u64::from(len),
            buffer_offset: 0,
        })
    }

    /// Checks that a request lies inside the piece, without mapping it.
    pub fn check_range(
        &self,
        piece: PieceIndex,
        offset: u32,
        len: u32,
    ) -> Result<(), StorageError> {
        let piece_size = self
            .layout
            .piece_size(piece)
            .ok_or(StorageError::OutOfRange)?;
        if u64::from(offset) + u64::from(len) > u64::from(piece_size) {
            return Err(StorageError::OutOfRange);
        }
        Ok(())
    }

    /// The pieces that contain data of a file; `None` for an empty file.
    pub fn piece_range(&self, file: FileIndex) -> Option<RangeInclusive<PieceIndex>> {
        let span = self.files.get(file.as_usize())?;
        if span.end == span.start {
            return None;
        }
        let length = u64::from(self.layout.piece_length());
        let first = u32::try_from(span.start / length).ok()?;
        let last = u32::try_from((span.end - 1) / length).ok()?;
        Some(PieceIndex::new(first)..=PieceIndex::new(last))
    }

    /// How much each piece is wanted, from file priorities: the highest priority of any
    /// file with data in the piece, `SKIP` if none. Padding files do not count.
    pub fn piece_priorities(&self, priorities: &FilePriorities) -> Vec<FilePriority> {
        let mut result = vec![FilePriority::SKIP; self.layout.num_pieces() as usize];
        for (index, span) in self.files.iter().enumerate() {
            let file = FileIndex::new(index as u32);
            let priority = priorities.get(file).unwrap_or_default();
            if span.pad || priority == FilePriority::SKIP {
                continue;
            }
            if let Some(range) = self.piece_range(file) {
                for slot in &mut result[range.start().as_usize()..=range.end().as_usize()] {
                    *slot = (*slot).max(priority);
                }
            }
        }
        result
    }
}

/// Iterator over the [`FileSlice`]s of a request.
#[derive(Debug, Clone)]
pub struct Slices<'a> {
    map: &'a FileMap,
    next_file: usize,
    position: u64,
    end: u64,
    buffer_offset: u32,
}

impl Iterator for Slices<'_> {
    type Item = FileSlice;

    fn next(&mut self) -> Option<FileSlice> {
        while self.position < self.end {
            let span = *self.map.files.get(self.next_file)?;
            let file = FileIndex::new(self.next_file as u32);
            self.next_file += 1;
            if span.end <= self.position {
                continue; // empty file
            }
            let chunk_end = span.end.min(self.end);
            // At most `end - position`, which came from a u32 length.
            let len = (chunk_end - self.position) as u32;
            let slice = FileSlice {
                file,
                file_offset: self.position - span.start,
                len,
                buffer_offset: self.buffer_offset,
                pad: span.pad,
            };
            self.position = chunk_end;
            self.buffer_offset += len;
            return Some(slice);
        }
        None
    }
}

/// The path of each file under the download directory, adapted to the file system.
#[derive(Debug, Clone)]
pub struct DiskPaths {
    root: PathBuf,
    relative: Vec<TorrentPath>,
}

impl DiskPaths {
    /// Applies `platform`'s naming rules and renames anything that would then collide.
    pub fn new(
        info: &Info,
        root: impl AsRef<Path>,
        platform: Platform,
    ) -> Result<Self, StorageError> {
        let root = root.as_ref();
        let root = std::path::absolute(root)
            .map_err(|e| StorageError::io("resolve", root.to_owned(), e))?;
        let mut relative = Vec::with_capacity(info.files().len());
        for file in info.files() {
            let parts = file
                .path()
                .components()
                .iter()
                .map(|c| platform.on_disk_component(c))
                .collect();
            relative.push(
                TorrentPath::new(parts)
                    .ok_or_else(|| StorageError::InvalidPath(file.path().to_string()))?,
            );
        }
        let pads = info.files().iter().map(|f| f.flags().pad);
        resolve_conflicts(relative.iter_mut().zip(pads), platform.case_rule());
        Ok(Self { root, relative })
    }

    /// The download directory, as an absolute path.
    pub fn root(&self) -> &Path {
        &self.root
    }

    /// A file's path below the root.
    pub fn relative(&self, file: FileIndex) -> Option<&TorrentPath> {
        self.relative.get(file.as_usize())
    }

    /// A file's full path.
    pub fn full_path(&self, file: FileIndex) -> Option<PathBuf> {
        let relative = self.relative(file)?;
        Some(
            relative
                .components()
                .iter()
                .fold(self.root.clone(), |path, part| path.join(part)),
        )
    }
}

//! The `info` dictionary of a torrent: what is shared and how it is cut into pieces.

use arivi_bencode::Ref;
use sha1::{Digest, Sha1};

use crate::info_hash::{InfoHash, InfoHashV1};
use crate::path::{CaseRule, TorrentPath, resolve_conflicts, sanitize_component};
use crate::piece::{LayoutError, MAX_PIECE_LENGTH, PieceLayout};
use crate::types::{FileIndex, PieceIndex};

/// Limits applied when reading untrusted torrents. Defaults match libtorrent.
#[derive(Debug, Clone, Copy)]
pub struct Limits {
    /// Most pieces accepted (0x200000, about 2 million).
    pub max_pieces: u32,
    /// Deepest directory nesting accepted.
    pub max_path_depth: usize,
    /// Bencode nesting and size limits.
    pub bencode: arivi_bencode::Limits,
}

impl Default for Limits {
    fn default() -> Self {
        Self {
            max_pieces: 0x20_0000,
            max_path_depth: 100,
            bencode: arivi_bencode::Limits {
                max_depth: 100,
                max_nodes: 3_000_000,
            },
        }
    }
}

/// Why a torrent was rejected.
#[derive(Debug, Clone, PartialEq, Eq, thiserror::Error)]
#[non_exhaustive]
pub enum TorrentError {
    /// Not valid Bencode.
    #[error("invalid bencoding: {0}")]
    Bencode(#[from] arivi_bencode::Error),
    /// The top level is not a dictionary.
    #[error("torrent is not a dictionary")]
    NotADictionary,
    /// A field is missing or has the wrong type or value.
    #[error("missing or invalid `{0}`")]
    Field(&'static str),
    /// A file length is negative, too large or the total is zero.
    #[error("invalid length")]
    InvalidLength,
    /// Impossible piece size or count.
    #[error("invalid piece layout: {0}")]
    Layout(#[from] LayoutError),
    /// More pieces than the configured limit.
    #[error("too many pieces")]
    TooManyPieces,
    /// The piece hash string does not match the content size.
    #[error("piece hashes do not match the content size")]
    InvalidPieces,
    /// A multi-file torrent without files.
    #[error("torrent has no files")]
    NoFiles,
    /// A path with too many components.
    #[error("file path nested too deep")]
    PathTooDeep,
    /// A BitTorrent v2-only torrent.
    #[error("BitTorrent v2-only torrents are not supported yet")]
    UnsupportedVersion,
}

/// Special properties of a file (BEP 47).
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct FileFlags {
    /// Alignment padding; never written to disk.
    pub pad: bool,
    /// Hidden file.
    pub hidden: bool,
    /// Executable file.
    pub executable: bool,
    /// A symbolic link (zero length).
    pub symlink: bool,
}

/// One file of a torrent.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct FileEntry {
    path: TorrentPath,
    length: u64,
    offset: u64,
    flags: FileFlags,
    symlink_target: Option<TorrentPath>,
}

impl FileEntry {
    /// Where the file belongs, relative to the download directory.
    pub fn path(&self) -> &TorrentPath {
        &self.path
    }

    /// Size in bytes.
    pub fn length(&self) -> u64 {
        self.length
    }

    /// Where the file starts in the torrent's content.
    pub fn offset(&self) -> u64 {
        self.offset
    }

    /// File attributes.
    pub fn flags(&self) -> FileFlags {
        self.flags
    }

    /// The link target for symbolic links. Not validated yet: the storage layer
    /// will not create links until targets are checked.
    pub fn symlink_target(&self) -> Option<&TorrentPath> {
        self.symlink_target.as_ref()
    }
}

/// A parsed and validated `info` dictionary (v1).
#[derive(Debug, Clone)]
pub struct Info {
    raw: Box<[u8]>,
    pieces_offset: usize,
    info_hash: InfoHash,
    name: String,
    layout: PieceLayout,
    files: Vec<FileEntry>,
    private: bool,
    multi_file: bool,
    meta_version: Option<u8>,
}

impl Info {
    /// Parses the raw bytes of an `info` dictionary, as received through metadata exchange.
    pub fn from_bytes(raw: &[u8]) -> Result<Self, TorrentError> {
        Self::from_bytes_with(raw, &Limits::default())
    }

    /// Like [`Info::from_bytes`] with explicit limits.
    pub fn from_bytes_with(raw: &[u8], limits: &Limits) -> Result<Self, TorrentError> {
        let doc = arivi_bencode::parse_with(raw, limits.bencode)?;
        Self::from_ref(doc.root(), limits)
    }

    /// Builds from a parsed dictionary; the hash covers its exact input bytes.
    pub(crate) fn from_ref(dict: Ref<'_, '_>, limits: &Limits) -> Result<Self, TorrentError> {
        if dict.entries().is_none() {
            return Err(TorrentError::Field("info"));
        }
        let raw = dict.raw();
        let hash = InfoHashV1::from_bytes(Sha1::digest(raw).into());

        let Some(pieces) = dict.get(b"pieces") else {
            return Err(if dict.get(b"file tree").is_some() {
                TorrentError::UnsupportedVersion
            } else {
                TorrentError::Field("pieces")
            });
        };
        let pieces_bytes = pieces.as_bytes().ok_or(TorrentError::Field("pieces"))?;
        if pieces_bytes.len() % 20 != 0 {
            return Err(TorrentError::InvalidPieces);
        }

        let piece_length = dict
            .get(b"piece length")
            .and_then(Ref::as_int)
            .and_then(|n| u32::try_from(n).ok())
            .filter(|&n| (1..=MAX_PIECE_LENGTH).contains(&n))
            .ok_or(TorrentError::Field("piece length"))?;

        let name_raw = text(dict, b"name.utf-8", b"name").ok_or(TorrentError::Field("name"))?;
        let name = sanitize_component(name_raw, false).unwrap_or_else(|| hash.to_string());

        let multi_file = match dict.get(b"files") {
            Some(_) => true,
            None if dict.get(b"length").is_some() => false,
            None => return Err(TorrentError::NoFiles),
        };
        let mut files = if multi_file {
            multi_file_entries(dict, &name, limits)?
        } else {
            vec![single_file_entry(dict, &name)?]
        };
        if files.is_empty() {
            return Err(TorrentError::NoFiles);
        }

        let mut total: u64 = 0;
        for file in &mut files {
            file.offset = total;
            total = total
                .checked_add(file.length)
                .ok_or(TorrentError::InvalidLength)?;
        }
        let layout = PieceLayout::new(piece_length, total).map_err(|e| match e {
            LayoutError::Empty => TorrentError::InvalidLength,
            other => TorrentError::Layout(other),
        })?;
        if layout.num_pieces() > limits.max_pieces {
            return Err(TorrentError::TooManyPieces);
        }
        if pieces_bytes.len() != layout.num_pieces() as usize * 20 {
            return Err(TorrentError::InvalidPieces);
        }

        resolve_conflicts(
            files.iter_mut().map(|f| (&mut f.path, f.flags.pad)),
            CaseRule::Sensitive,
        );

        Ok(Self {
            pieces_offset: pieces.range().end - pieces_bytes.len() - dict.range().start,
            raw: raw.into(),
            info_hash: InfoHash::V1(hash),
            name,
            layout,
            files,
            private: dict
                .get(b"private")
                .and_then(Ref::as_int)
                .is_some_and(|n| n != 0),
            multi_file,
            meta_version: dict
                .get(b"meta version")
                .and_then(Ref::as_int)
                .and_then(|n| u8::try_from(n).ok()),
        })
    }

    /// The torrent's identity.
    pub fn info_hash(&self) -> InfoHash {
        self.info_hash
    }

    /// The sanitised name; the root directory of a multi-file torrent.
    pub fn name(&self) -> &str {
        &self.name
    }

    /// Piece and block geometry.
    pub fn layout(&self) -> &PieceLayout {
        &self.layout
    }

    /// All files in torrent order.
    pub fn files(&self) -> &[FileEntry] {
        &self.files
    }

    /// One file.
    pub fn file(&self, index: FileIndex) -> Option<&FileEntry> {
        self.files.get(index.as_usize())
    }

    /// The SHA-1 of a piece.
    pub fn piece_hash(&self, piece: PieceIndex) -> Option<&[u8; 20]> {
        let end = self.pieces_offset + self.layout.num_pieces() as usize * 20;
        let (hashes, _) = self.raw.get(self.pieces_offset..end)?.as_chunks::<20>();
        hashes.get(piece.as_usize())
    }

    /// BEP 27: peers may only come from the tracker.
    pub fn is_private(&self) -> bool {
        self.private
    }

    /// False for a torrent with a single file at the root.
    pub fn is_multi_file(&self) -> bool {
        self.multi_file
    }

    /// The `meta version` field of a hybrid torrent; hybrid support is not complete.
    pub fn meta_version(&self) -> Option<u8> {
        self.meta_version
    }

    /// The exact bytes that were hashed, to serve through metadata exchange.
    pub fn raw(&self) -> &[u8] {
        &self.raw
    }
}

/// A string field, preferring the `.utf-8` variant like libtorrent.
fn text<'a>(dict: Ref<'_, 'a>, preferred: &[u8], fallback: &[u8]) -> Option<&'a [u8]> {
    dict.get(preferred)
        .and_then(Ref::as_bytes)
        .or_else(|| dict.get(fallback).and_then(Ref::as_bytes))
}

fn flags(dict: Ref<'_, '_>) -> FileFlags {
    let mut flags = FileFlags::default();
    for &c in dict
        .get(b"attr")
        .and_then(Ref::as_bytes)
        .unwrap_or_default()
    {
        match c {
            b'l' => flags.symlink = true,
            b'x' => flags.executable = true,
            b'h' => flags.hidden = true,
            b'p' => flags.pad = true,
            _ => {}
        }
    }
    flags
}

/// Reads a file length; symlinks have none.
fn length(dict: Ref<'_, '_>, flags: FileFlags) -> Result<u64, TorrentError> {
    if flags.symlink {
        return Ok(0);
    }
    dict.get(b"length")
        .and_then(Ref::as_int)
        .and_then(|n| u64::try_from(n).ok())
        .ok_or(TorrentError::InvalidLength)
}

/// Targets live in the same namespace as file paths, so a multi-file torrent's
/// name is prepended (`root` is `None` for a single-file torrent).
fn symlink_target(
    dict: Ref<'_, '_>,
    flags: &mut FileFlags,
    root: Option<&str>,
    limits: &Limits,
) -> Result<Option<TorrentPath>, TorrentError> {
    if !flags.symlink {
        return Ok(None);
    }
    let parts = dict.get(b"symlink path").and_then(Ref::list);
    let parts: Vec<_> = parts.into_iter().flatten().collect();
    if parts.len() > limits.max_path_depth {
        return Err(TorrentError::PathTooDeep);
    }
    if parts.is_empty() {
        flags.symlink = false; // a link without a target is a plain empty file
        return Ok(None);
    }
    let mut target: Vec<String> = root.map(str::to_owned).into_iter().collect();
    target.extend(components(&parts, "symlink path")?);
    Ok(Some(TorrentPath::from_safe(target)))
}

fn components(parts: &[Ref<'_, '_>], field: &'static str) -> Result<Vec<String>, TorrentError> {
    parts
        .iter()
        .map(|part| {
            let raw = part.as_bytes().ok_or(TorrentError::Field(field))?;
            Ok(sanitize_component(raw, true).unwrap_or_else(|| "_".to_owned()))
        })
        .collect()
}

fn single_file_entry(dict: Ref<'_, '_>, name: &str) -> Result<FileEntry, TorrentError> {
    let mut file_flags = flags(dict);
    let length = length(dict, file_flags)?;
    let target = symlink_target(dict, &mut file_flags, None, &Limits::default())?;
    Ok(FileEntry {
        path: TorrentPath::from_safe(vec![name.to_owned()]),
        length,
        offset: 0,
        flags: file_flags,
        symlink_target: target,
    })
}

fn multi_file_entries(
    dict: Ref<'_, '_>,
    name: &str,
    limits: &Limits,
) -> Result<Vec<FileEntry>, TorrentError> {
    let list = dict
        .get(b"files")
        .and_then(Ref::list)
        .ok_or(TorrentError::Field("files"))?;
    let mut entries = Vec::new();
    for file in list {
        file.entries().ok_or(TorrentError::Field("files"))?;
        let mut file_flags = flags(file);
        let length = length(file, file_flags)?;
        let parts = file
            .get(b"path.utf-8")
            .and_then(Ref::list)
            .or_else(|| file.get(b"path").and_then(Ref::list));
        let parts: Vec<_> = parts.into_iter().flatten().collect();
        if parts.len() > limits.max_path_depth {
            return Err(TorrentError::PathTooDeep);
        }
        let mut path = if parts.is_empty() {
            if !file_flags.pad {
                return Err(TorrentError::Field("path"));
            }
            vec![".pad".to_owned(), length.to_string()]
        } else {
            let mut path = vec![name.to_owned()];
            path.extend(components(&parts, "path")?);
            path
        };
        if path.iter().any(|c| c.contains("_____padding_file_")) {
            file_flags.pad = true; // BitComet's way of marking padding
        }
        let target = symlink_target(file, &mut file_flags, Some(name), limits)?;
        entries.push(FileEntry {
            path: TorrentPath::from_safe(std::mem::take(&mut path)),
            length,
            offset: 0,
            flags: file_flags,
            symlink_target: target,
        });
    }
    Ok(entries)
}

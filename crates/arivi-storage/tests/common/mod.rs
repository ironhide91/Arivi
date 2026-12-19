//! Builds real torrents with real content for the tests.
#![allow(dead_code, missing_docs, unreachable_pub)]

use std::collections::BTreeMap;
use std::sync::Arc;

use arivi_bencode::{Value, encode};
use arivi_core::{Info, PieceIndex};
use sha1::{Digest, Sha1};

pub struct FileSpec {
    pub path: Vec<String>,
    pub len: usize,
    pub pad: bool,
}

pub fn file(path: &[&str], len: usize) -> FileSpec {
    FileSpec {
        path: path.iter().map(|p| (*p).to_owned()).collect(),
        len,
        pad: false,
    }
}

pub fn pad(len: usize) -> FileSpec {
    FileSpec {
        path: vec![".pad".to_owned(), len.to_string()],
        len,
        pad: true,
    }
}

pub struct Fixture {
    pub info: Arc<Info>,
    /// The torrent's content: every file back to back, padding as zeros.
    pub content: Vec<u8>,
    /// Each file's range in `content`, in torrent order.
    pub ranges: Vec<std::ops::Range<usize>>,
}

/// Deterministic pseudo-random bytes (xorshift), different for each seed.
pub fn random_bytes(len: usize, seed: u64) -> Vec<u8> {
    let mut state = seed.wrapping_mul(0x9E37_79B9_7F4A_7C15) | 1;
    (0..len)
        .map(|_| {
            state ^= state << 13;
            state ^= state >> 7;
            state ^= state << 17;
            (state >> 32) as u8
        })
        .collect()
}

fn bytes(s: &str) -> Value {
    Value::Bytes(s.as_bytes().to_vec())
}

fn dict<const N: usize>(entries: [(&str, Value); N]) -> Value {
    Value::Dict(BTreeMap::from(
        entries.map(|(k, v)| (k.as_bytes().to_vec(), v)),
    ))
}

/// Builds the metadata for the given layout; `hashes` computes real piece hashes from content.
fn build_info(
    files: &[FileSpec],
    piece_length: u32,
    content: Option<&[u8]>,
    total: usize,
) -> Arc<Info> {
    let pieces: Vec<u8> = match content {
        Some(content) => content
            .chunks(piece_length as usize)
            .flat_map(Sha1::digest)
            .collect(),
        None => vec![0; total.div_ceil(piece_length as usize) * 20],
    };
    let list = files.iter().map(|f| {
        let path = Value::List(f.path.iter().map(|p| bytes(p)).collect());
        let mut entries = BTreeMap::from([
            (b"length".to_vec(), Value::Int(f.len as i64)),
            (b"path".to_vec(), path),
        ]);
        if f.pad {
            entries.insert(b"attr".to_vec(), bytes("p"));
        }
        Value::Dict(entries)
    });
    let info = dict([
        ("name", bytes("root")),
        ("piece length", Value::Int(i64::from(piece_length))),
        ("pieces", Value::Bytes(pieces)),
        ("files", Value::List(list.collect())),
    ]);
    Arc::new(Info::from_bytes(&encode(&info)).expect("valid test torrent"))
}

pub fn build(files: &[FileSpec], piece_length: u32) -> Fixture {
    let mut content = Vec::new();
    let mut ranges = Vec::new();
    for (index, f) in files.iter().enumerate() {
        let start = content.len();
        if f.pad {
            content.resize(start + f.len, 0);
        } else {
            content.extend(random_bytes(f.len, index as u64 + 1));
        }
        ranges.push(start..content.len());
    }
    let info = build_info(files, piece_length, Some(&content), content.len());
    Fixture {
        info,
        content,
        ranges,
    }
}

/// Metadata only, with zeroed hashes: enough for mapping tests.
pub fn build_without_content(files: &[FileSpec], piece_length: u32) -> Arc<Info> {
    let total = files.iter().map(|f| f.len).sum();
    build_info(files, piece_length, None, total)
}

/// Every block of the torrent as (piece, offset in piece, range in content).
pub fn blocks(
    fixture: &Fixture,
    block_size: u32,
) -> Vec<(PieceIndex, u32, std::ops::Range<usize>)> {
    let layout = fixture.info.layout();
    let mut out = Vec::new();
    for piece in 0..layout.num_pieces() {
        let index = PieceIndex::new(piece);
        let size = layout.piece_size(index).expect("in range");
        let base = layout.piece_offset(index).expect("in range") as usize;
        let mut offset = 0;
        while offset < size {
            let len = block_size.min(size - offset);
            out.push((
                index,
                offset,
                base + offset as usize..base + (offset + len) as usize,
            ));
            offset += len;
        }
    }
    out
}

/// Deterministic shuffle.
pub fn shuffle<T>(items: &mut [T], seed: u64) {
    let mut state = seed | 1;
    for i in (1..items.len()).rev() {
        state ^= state << 13;
        state ^= state >> 7;
        state ^= state << 17;
        items.swap(i, (state % (i as u64 + 1)) as usize);
    }
}

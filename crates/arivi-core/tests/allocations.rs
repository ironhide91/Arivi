//! Counts heap allocations while loading torrents. One test only: counters are process-wide.

#![forbid(unsafe_code)]

use std::collections::BTreeMap;
use std::hint::black_box;

use arivi_bencode::{Value, encode};
use arivi_core::Torrent;

#[global_allocator]
static ALLOC: dhat::Alloc = dhat::Alloc;

fn bytes(s: &str) -> Value {
    Value::Bytes(s.as_bytes().to_vec())
}

fn dict<const N: usize>(entries: [(&str, Value); N]) -> Value {
    Value::Dict(BTreeMap::from(
        entries.map(|(k, v)| (k.as_bytes().to_vec(), v)),
    ))
}

fn torrent(files: i64) -> Vec<u8> {
    let list = (0..files).map(|i| {
        let path = Value::List(vec![
            bytes(&format!("dir-{}", i % 100)),
            bytes(&format!("file-{i:06}.bin")),
        ]);
        dict([("length", Value::Int(16_384)), ("path", path)])
    });
    let info = dict([
        ("name", bytes("root")),
        ("piece length", Value::Int(16_384)),
        ("pieces", Value::Bytes(vec![7; files as usize * 20])),
        ("files", Value::List(list.collect())),
    ]);
    encode(&dict([("announce", bytes("http://t/a")), ("info", info)]))
}

fn blocks<R>(f: impl FnOnce() -> R) -> (u64, u64) {
    let before = dhat::HeapStats::get();
    drop(black_box(f()));
    let after = dhat::HeapStats::get();
    (
        after.total_blocks - before.total_blocks,
        after.total_bytes - before.total_bytes,
    )
}

#[test]
fn allocation_counts() {
    let _profiler = dhat::Profiler::builder().testing().build();
    for files in [10, 10_000] {
        let data = torrent(files);
        let (parse_blocks, parse_bytes) =
            blocks(|| arivi_bencode::parse(black_box(&data)).map(drop));
        let (blocks, bytes) = blocks_of_torrent(&data);
        println!(
            "files={files} input={}B: bencode only {parse_blocks} allocs/{parse_bytes}B, full load {blocks} allocs/{bytes}B ({:.1} per file)",
            data.len(),
            blocks as f64 / files as f64
        );
    }
}

fn blocks_of_torrent(data: &[u8]) -> (u64, u64) {
    blocks(|| Torrent::from_bytes(black_box(data)))
}
